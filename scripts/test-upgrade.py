#!/usr/bin/env python3
"""Upgrade the published baseline inside disposable Jellyfin containers."""
import hashlib
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile


ROOT = Path(__file__).resolve().parents[1]
BASELINE = json.loads((ROOT / 'docs/release-1.1.0.0-provenance.json').read_text())
GUID = json.loads((ROOT / 'manifest.json').read_text())[0]['guid']
SDK = 'mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd'
JELLYFIN = 'jellyfin/jellyfin@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771'
NGINX = 'nginx@sha256:7fc0fb4af7bf006aeb31aea88069976060f8f0a0a86b667126742cc17f4e31ae'
CHUNK = 8 * 1024 * 1024


def command(*args):
    return subprocess.check_output(args, text=True).strip()


def sha(data):
    return hashlib.sha256(data).hexdigest()


def baseline_zip():
    name = f"MediaUpload_{BASELINE['version']}.zip"
    archive = ROOT / '.test-artifacts/approved' / name
    archive.parent.mkdir(parents=True, exist_ok=True)
    if not archive.exists():
        url = f"https://github.com/FabianFig/jellyfin-media-upload/releases/download/v{BASELINE['version']}/{name}"
        with urllib.request.urlopen(url, timeout=60) as response:
            data = response.read(2 * 1024 * 1024 + 1)
        assert len(data) <= 2 * 1024 * 1024 and sha(data) == BASELINE['zipSha256']
        archive.write_bytes(data)
    assert sha(archive.read_bytes()) == BASELINE['zipSha256'], 'Published baseline ZIP mismatch'
    return archive


def candidate_zip(work):
    props = ET.parse(ROOT / 'Directory.Build.props')
    version = props.findtext('.//Version')
    abi = props.findtext('.//TargetAbi')
    # Exercise a real version transition without changing or publishing 1.1.0.0.
    if version == BASELINE['version']:
        parts = list(map(int, version.split('.')))
        parts[-1] += 1
        version = '.'.join(map(str, parts))
    assert tuple(map(int, version.split('.'))) > tuple(map(int, BASELINE['version'].split('.')))
    output = work / 'publish'
    relative = output.relative_to(ROOT)
    subprocess.run(['docker', 'run', '--rm', '--cpus=1', '-v', 'mediaupload-nuget:/packages',
                    SDK, 'chown', f'{os.getuid()}:{os.getgid()}', '/packages'], check=True)
    subprocess.run([
        'docker', 'run', '--rm', '--cpus=2', '-u', f'{os.getuid()}:{os.getgid()}',
        '-e', 'HOME=/tmp', '-e', 'NUGET_PACKAGES=/tmp/nuget',
        '-v', 'mediaupload-nuget:/tmp/nuget', '-v', f'{ROOT}:/src', '-w', '/src', SDK,
        'dotnet', 'publish', 'Jellyfin.Plugin.MediaUpload', '-c', 'Release',
        '-p:RestoreLockedMode=true', '-warnaserror', f'-p:Version={version}', '-o', f'/src/{relative}',
    ], check=True)
    assert [p.name for p in output.glob('*.dll')] == ['Jellyfin.Plugin.MediaUpload.dll']
    repository = work / 'repository'
    repository.mkdir(mode=0o755)
    metadata = {'guid': GUID, 'name': 'Media Upload', 'version': version,
                'targetAbi': abi, 'assemblies': ['Jellyfin.Plugin.MediaUpload.dll']}
    archive = repository / 'candidate.zip'
    with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr('meta.json', json.dumps(metadata))
        for name, path in [('Jellyfin.Plugin.MediaUpload.dll', output / 'Jellyfin.Plugin.MediaUpload.dll'),
                           ('LICENSE', ROOT / 'LICENSE'), ('NOTICE', ROOT / 'NOTICE')]:
            z.write(path, name)
    return repository, version, abi, sha((output / 'Jellyfin.Plugin.MediaUpload.dll').read_bytes())


class Server:
    def __init__(self, work):
        self.work = work
        self.token = None
        self.containers = []
        self.network = None
        suffix = secrets.token_hex(6)
        self.name = 'mu-upgrade-server-' + suffix
        self.repo_name = 'mu-upgrade-repository-' + suffix

    def container(self, *args):
        container_id = command('docker', 'run', '-d', '--label', 'media-upload-test=upgrade', *args)
        self.containers.append(container_id)
        return container_id

    def start(self, repository):
        self.network = command('docker', 'network', 'create', 'mu-upgrade-' + secrets.token_hex(6))
        self.container('--name', self.repo_name, '--network', self.network,
                       '--cpus=1', '--memory=128m', '-v', f'{repository}:/usr/share/nginx/html:ro', NGINX)
        args = ['--name', self.name, '--network', self.network, '--cpus=2', '--memory=2g',
                '--pids-limit=512', '--user', f'{os.getuid()}:{os.getgid()}', '-p', '127.0.0.1::8096']
        for name, target in [('config', '/config'), ('cache', '/cache'),
                             ('movies', '/media/uploads/movies'), ('arabic', '/media/uploads/arabicfilms')]:
            args += ['-v', f'{self.work / name}:{target}']
        self.container(*args, JELLYFIN)
        self.address()
        self.wait()

    def address(self):
        port = command('docker', 'port', self.name, '8096/tcp').rsplit(':', 1)[1]
        self.base = 'http://127.0.0.1:' + port

    def restart(self):
        command('docker', 'restart', self.name)
        # Docker may allocate a different ephemeral host port after restart.
        self.address()
        self.wait()

    def request(self, method, path, body=None, *, token=None, headers=None, expected=200):
        hdr = {'Authorization': 'MediaBrowser Client="UpgradeTest", Device="Fixture", DeviceId="upgrade", Version="1"'}
        auth = self.token if token is None else token
        if auth:
            hdr['Authorization'] += f', Token="{auth}"'
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
            hdr['Content-Type'] = 'application/json'
        hdr.update(headers or {})
        req = urllib.request.Request(self.base + path, data=body, headers=hdr, method=method)
        try:
            response = urllib.request.urlopen(req, timeout=120)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            assert response.status == expected, f'{method} {path}: expected {expected}, got {response.status}'
            return json.loads(data) if data else None

    def wait(self):
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            try:
                path = '/Plugins' if self.token else '/Startup/User'
                self.request('GET', path)
                return
            except (OSError, AssertionError):
                time.sleep(.25)
        raise AssertionError('Disposable Jellyfin did not become ready')

    def close(self):
        for container in reversed(self.containers):
            subprocess.run(['docker', 'rm', '-f', container], check=True, stdout=subprocess.DEVNULL)
        if self.network:
            subprocess.run(['docker', 'network', 'rm', self.network], check=True, stdout=subprocess.DEVNULL)


def plugin(server, version):
    matches = [p for p in server.request('GET', '/Plugins')
               if p['Id'].replace('-', '') == GUID.replace('-', '') and p['Version'] == version]
    assert len(matches) == 1 and matches[0]['Status'] == 'Active', 'Expected plugin version is not Active'


def create(server, destination, folder, files):
    payload = {'destinationId': destination, 'folderName': folder, 'files': [
        {'clientKey': str(i), 'fileName': name, 'sizeBytes': len(data), 'fingerprint': sha(data)}
        for i, (name, data) in enumerate(files)]}
    return server.request('POST', '/MediaUpload/Sessions', payload)


def upload(server, session, file, content, start=0, end=None):
    end = len(content) if end is None else end
    data = content[start:end]
    path = f"/MediaUpload/Sessions/{session['batchId']}/Files/{file['fileId']}"
    server.request('PATCH', path, data, headers={
        'Content-Type': 'application/octet-stream',
        'Content-Range': f'bytes {start}-{end - 1}/{len(content)}',
        'X-MediaUpload-Chunk-Sha256': sha(data),
    })


def finalise(server, session):
    result = server.request('POST', f"/MediaUpload/Sessions/{session['batchId']}/Finalise")
    assert result['filesFinalised']
    return result


def verify_upgrade(server, repository, version, abi, dll_hash):
    password = secrets.token_hex(24)
    server.request('GET', '/Startup/User')
    server.request('POST', '/Startup/User', {'Name': 'upgradeadmin', 'Password': password}, expected=204)
    server.request('POST', '/Startup/Configuration', {'ServerName': 'Upgrade Test', 'UICulture': 'en-GB',
                   'MetadataCountryCode': 'GB', 'PreferredMetadataLanguage': 'en'}, expected=204)
    server.request('POST', '/Startup/Complete', expected=204)
    server.token = server.request('POST', '/Users/AuthenticateByName', {'Username': 'upgradeadmin', 'Pw': password})['AccessToken']
    plugin(server, BASELINE['version'])
    other_password = secrets.token_hex(24)
    other = server.request('POST', '/Users/New', {'Name': 'otheradmin', 'Password': other_password})
    other['Policy']['IsAdministrator'] = True
    server.request('POST', '/Users/' + other['Id'] + '/Policy', other['Policy'], expected=204)
    other_token = server.request('POST', '/Users/AuthenticateByName', {'Username': 'otheradmin', 'Pw': other_password})['AccessToken']
    for name, path in [('Movies', '/media/uploads/movies'), ('Arabic Films', '/media/uploads/arabicfilms')]:
        query = urllib.parse.urlencode({'name': name, 'collectionType': 'movies', 'paths': path, 'refreshLibrary': 'false'})
        server.request('POST', '/Library/VirtualFolders?' + query,
                       {'LibraryOptions': {'EnableRealtimeMonitor': False}}, expected=204)
    assert server.request('GET', '/MediaUpload/Bootstrap')['destinations'] == []
    settings = server.request('GET', '/MediaUpload/Settings')
    locations = settings.pop('locations')
    destination = next(p['destinationId'] for p in locations if p['libraryName'] == 'Movies')
    settings['enabledDestinationIds'] = [destination]
    settings['chunkSizeMiB'] = CHUNK // (1024 * 1024)
    settings['sessionTtlHours'] = 48
    settings['maxConcurrentSessions'] = 5
    server.request('PUT', '/MediaUpload/Settings', settings)
    before_settings = server.request('GET', '/MediaUpload/Settings')
    before_libraries = server.request('GET', '/Library/VirtualFolders')

    completed_data = b'completed synthetic movie' * 32
    completed = create(server, destination, 'Upgrade Completed (2026)', [('Completed.2026.mkv', completed_data)])
    upload(server, completed, completed['files'][0], completed_data)
    outcome = finalise(server, completed)
    receipts = server.work / 'movies/.grab/jellyfin-media-upload/.receipts'
    receipt = receipts / (completed['batchId'] + '.json')
    before_receipt = receipt.read_bytes()
    completed_path = server.work / 'movies' / completed['folderName'] / completed['files'][0]['targetFileName']
    assert completed_path.read_bytes() == completed_data

    movie = b'R' * (CHUNK + 37)
    subtitle = '1\n00:00:00,100 --> 00:00:01,500\nاختبار\n'.encode()
    active = create(server, destination, 'Upgrade Resume (2026)',
                    [('Resume.2026.mkv', movie), ('Resume.ar.forced.srt', subtitle)])
    upload(server, active, active['files'][0], movie, end=CHUNK)
    path = '/MediaUpload/Sessions/' + active['batchId']
    checksums_path = path + '/Files/' + active['files'][0]['fileId'] + '/Checksums'
    before_checksums = server.request('GET', checksums_path)
    assert before_checksums['committedBytes'] == CHUNK
    assert before_checksums['chunks'][0]['sha256'] == sha(movie[:CHUNK])
    cancel_data = b'cancel after upgrade'
    cancelled = create(server, destination, 'Upgrade Cancel (2026)', [('Cancel.2026.mkv', cancel_data)])
    upload(server, cancelled, cancelled['files'][0], cancel_data)
    print('UPGRADE_BASELINE_OK partial upload, completion receipt, cancellable session, explicit destination', flush=True)

    source_url = f'http://{server.repo_name}/candidate.zip'
    entry = {'guid': GUID, 'name': 'Media Upload', 'owner': 'Upgrade test fixture', 'versions': [{
        'version': version, 'targetAbi': abi, 'sourceUrl': source_url,
        'checksum': hashlib.md5((repository / 'candidate.zip').read_bytes()).hexdigest(),
    }]}
    (repository / 'manifest.json').write_text(json.dumps([entry]))
    repo_url = f'http://{server.repo_name}/manifest.json'
    server.request('POST', '/Repositories', [{'Name': 'Disposable upgrade fixture', 'Url': repo_url, 'Enabled': True}], expected=204)
    query = urllib.parse.urlencode({'assemblyGuid': GUID, 'version': version, 'repositoryUrl': repo_url})
    server.request('POST', '/Packages/Installed/Media%20Upload?' + query, expected=204)
    server.restart()
    plugin(server, version)
    dlls = list((server.work / 'config/plugins').glob(f'*_{version}/Jellyfin.Plugin.MediaUpload.dll'))
    assert len(dlls) == 1 and sha(dlls[0].read_bytes()) == dll_hash

    assert server.request('GET', '/MediaUpload/Settings') == before_settings
    # Library refresh can change timestamps, so compare IDs, paths and options.
    def library_settings(libraries):
        return sorted((p['ItemId'], p['Name'], p['Locations'], p['LibraryOptions']) for p in libraries)
    assert library_settings(server.request('GET', '/Library/VirtualFolders')) == library_settings(before_libraries)
    destinations = server.request('GET', '/MediaUpload/Bootstrap')['destinations']
    assert len(destinations) == 1 and destinations[0]['destinationId'] == destination
    assert receipt.read_bytes() == before_receipt
    assert completed_path.read_bytes() == completed_data
    assert finalise(server, completed) == outcome
    completed_status = server.request('GET', '/MediaUpload/Sessions/' + completed['batchId'])
    assert completed_status['state'] == 'Completed' and completed_status['outcome'] == outcome
    for session in [completed, active, cancelled]:
        owned = '/MediaUpload/Sessions/' + session['batchId']
        server.request('GET', owned, token=other_token, expected=403)
        server.request('POST', owned + '/Finalise', token=other_token, expected=403)
    assert server.request('GET', checksums_path) == before_checksums
    recovered = server.request('GET', path)
    assert recovered['files'][0]['committedBytes'] == CHUNK
    staged = server.work / 'movies/.grab/jellyfin-media-upload' / active['batchId'] / 'files/f0.part'
    assert sha(staged.read_bytes()) == sha(movie[:CHUNK])
    print('UPGRADE_RECOVERY_OK settings, libraries, receipt replay, owner isolation, committed offset and digests', flush=True)

    upload(server, active, active['files'][0], movie, start=CHUNK)
    upload(server, active, active['files'][1], subtitle)
    resumed_outcome = finalise(server, active)
    assert finalise(server, active) == resumed_outcome
    for file, data in zip(active['files'], [movie, subtitle]):
        published = server.work / 'movies' / active['folderName'] / file['targetFileName']
        assert sha(published.read_bytes()) == sha(data)
    server.request('DELETE', '/MediaUpload/Sessions/' + cancelled['batchId'], expected=204)
    assert not (server.work / 'movies' / cancelled['folderName']).exists()
    assert not (server.work / 'movies/.grab/jellyfin-media-upload' / cancelled['batchId']).exists()
    assert receipt.read_bytes() == before_receipt
    print('UPGRADE_RESUME_OK exact movie/subtitle content, repeated finalisation and cancellation', flush=True)
    return {'baselineVersion': BASELINE['version'], 'candidateVersion': version,
            'baselineZipSha256': BASELINE['zipSha256'], 'candidateDllSha256': dll_hash,
            'partialSession': True, 'completionReceipt': True, 'ownerIsolation': True,
            'settingsAndLibraries': True, 'resumeAndCancel': True}


def main():
    root = ROOT / '.test-artifacts/upgrade'
    root.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix='run-', dir=root))
    for name in ['config', 'cache', 'movies', 'arabic']:
        (work / name).mkdir(mode=0o750)
    archive = baseline_zip()
    directory = work / 'config/plugins' / f"MediaUpload_{BASELINE['version']}"
    directory.mkdir(parents=True)
    with zipfile.ZipFile(archive) as z:
        assert set(z.namelist()) == {'Jellyfin.Plugin.MediaUpload.dll', 'meta.json', 'LICENSE', 'NOTICE'}
        z.extractall(directory)
    repository, version, abi, dll_hash = candidate_zip(work)
    server = Server(work)
    try:
        server.start(repository)
        result = verify_upgrade(server, repository, version, abi, dll_hash)
        result['commit'] = command('git', '-C', str(ROOT), 'rev-parse', 'HEAD')
        (root / 'result.json').write_text(json.dumps(result, indent=2) + '\n')
        print(f"UPGRADE_TEST_PASSED {BASELINE['version']} -> {version} (disposable candidate only)", flush=True)
    finally:
        server.close()


if __name__ == '__main__':
    main()
