#!/usr/bin/env python3
"""Package only a clean, fully verified commit. All subprocess arguments are structured."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import xml.etree.ElementTree as ET
import zipfile
from datetime import datetime, timezone
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parents[1]
os.chdir(ROOT)
def git(*args):
    return subprocess.check_output(['git', *args], text=True).strip()

props = ET.parse(ROOT / 'Directory.Build.props').getroot()
version = props.findtext('.//Version')
abi = props.findtext('.//TargetAbi')
for value in (version, abi):
    if not re.fullmatch(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)', value or '') or any(int(p) > 65534 for p in value.split('.')):
        raise SystemExit('Invalid authoritative four-part version')
if os.environ.get('VERSION', version) != version or os.environ.get('TARGET_ABI', abi) != abi:
    raise SystemExit('Environment version must match Directory.Build.props')
if git('status', '--porcelain'):
    raise SystemExit('Packaging requires a clean committed tree')
commit = git('rev-parse', 'HEAD')
gates = json.loads((ROOT / '.test-artifacts/gates.json').read_text())
if gates != {'commit': commit, 'unit': True, 'fault': True, 'upgrade': True, 'integration': True, 'browser': True, 'large': True}:
    raise SystemExit('Missing complete verification gates for this exact commit')
name = f'MediaUpload_{version}.zip'
url = os.environ.get('SOURCE_URL', f'https://github.com/FabianFig/jellyfin-media-upload/releases/download/v{version}/{name}')
if urlparse(url).scheme != 'https' or not urlparse(url).netloc or '\n' in url or '\r' in url:
    raise SystemExit('SOURCE_URL must be an absolute HTTPS URL')
tag = os.environ.get('RELEASE_TAG')
if tag and (tag != 'v' + version or git('rev-parse', tag + '^{commit}') != commit):
    raise SystemExit('Release tag/version/checked-out commit mismatch')
release = ROOT / 'docs/release-1.1.0.0-provenance.json'
retained = json.loads(release.read_text()) if version == '1.1.0.0' else None
out = ROOT / 'out'
if retained:
    for filename, digest in retained['pluginSourceFiles'].items():
        if hashlib.sha256((ROOT/filename).read_bytes()).hexdigest() != digest:
            raise SystemExit('The retained version has implementation changes; increment the version')
    source = ROOT / '.test-artifacts/approved' / name
    if not source.exists():
        raise SystemExit('Place the original 1.1.0.0 ZIP in .test-artifacts/approved; it must not be rebuilt')
    if hashlib.sha256(source.read_bytes()).hexdigest() != retained['zipSha256']:
        raise SystemExit('Retained ZIP SHA-256 mismatch')
else:
    if out.exists(): shutil.rmtree(out)
    image = 'mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd'
    if shutil.which('dotnet'):
        command = ['dotnet','publish','Jellyfin.Plugin.MediaUpload','-c','Release','-o',str(out)]
    else:
        command = ['docker','run','--rm','--cpus=2','-u',f'{os.getuid()}:{os.getgid()}','-e','HOME=/tmp','-e','NUGET_PACKAGES=/tmp/nuget','-v','mediaupload-nuget:/tmp/nuget','-v',f'{ROOT}:/src','-w','/src',image,'dotnet','publish','Jellyfin.Plugin.MediaUpload','-c','Release','-o','/src/out']
    subprocess.run(command,check=True)
    checker = 'Jellyfin.Plugin.MediaUpload.FaultTests/bin/Release/net10.0/Jellyfin.Plugin.MediaUpload.FaultTests.dll'
    if shutil.which('dotnet'):
        check = ['dotnet', checker, 'metadata', version, str(out/'Jellyfin.Plugin.MediaUpload.dll')]
    else:
        check = ['docker','run','--rm','--cpus=2','-u',f'{os.getuid()}:{os.getgid()}','-v',f'{ROOT}:/src','-w','/src',image,'dotnet',checker,'metadata',version,'/src/out/Jellyfin.Plugin.MediaUpload.dll']
    subprocess.run(check,check=True)
    if sorted(p.name for p in out.glob('*.dll')) != ['Jellyfin.Plugin.MediaUpload.dll']:
        raise SystemExit('Unexpected framework assembly in publish output')
if git('rev-parse','HEAD') != commit or git('status','--porcelain'):
    raise SystemExit('Source changed during packaging')
metadata = {'guid':'c4f8a2d1-9e3b-4c6f-a712-8b3d5e91f042','name':'Media Upload','version':version,'targetAbi':abi,'status':'Active','assemblies':['Jellyfin.Plugin.MediaUpload.dll'],'sourceCommit':commit}
dist = ROOT/'dist'/version
dist.mkdir(parents=True,exist_ok=True)
archive = dist/name
if retained:
    shutil.copyfile(source,archive)
else:
    epoch = int(git('show','-s','--format=%ct','HEAD'))
    timestamp = datetime.fromtimestamp(epoch,timezone.utc)
    contents = {'Jellyfin.Plugin.MediaUpload.dll':(out/'Jellyfin.Plugin.MediaUpload.dll').read_bytes(),'meta.json':(json.dumps(metadata,indent=2)+'\n').encode(),'LICENSE':(ROOT/'LICENSE').read_bytes(),'NOTICE':(ROOT/'NOTICE').read_bytes()}
    with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED) as z:
        for filename,data in sorted(contents.items()):
            info=zipfile.ZipInfo(filename,timestamp.timetuple()[:6]);info.compress_type=zipfile.ZIP_DEFLATED;info.external_attr=0o100644<<16;z.writestr(info,data)
with zipfile.ZipFile(archive) as z:
    if set(z.namelist()) != {'Jellyfin.Plugin.MediaUpload.dll','meta.json','LICENSE','NOTICE'} or z.testzip():
        raise SystemExit('Invalid ZIP contents')
    actual=json.loads(z.read('meta.json'))
    if actual['version'] != version or actual['targetAbi'] != abi: raise SystemExit('Package version/ABI mismatch')
    dll_digest=hashlib.sha256(z.read('Jellyfin.Plugin.MediaUpload.dll')).hexdigest()
    if retained and dll_digest != retained['dllSha256']: raise SystemExit('Retained DLL mismatch')
payload=archive.read_bytes();md5=hashlib.md5(payload).hexdigest();sha=hashlib.sha256(payload).hexdigest()
for algorithm,digest in [('md5',md5),('sha256',sha)]:
    (dist/(name+'.'+algorithm)).write_text(f'{digest}  {name}\n')
manifest=json.loads((ROOT/'manifest.json').read_text())
if len(manifest) != 1 or manifest[0]['guid'] != metadata['guid']:
    raise SystemExit('Unexpected catalogue identity')
entry=manifest[0]['versions'][0]
if entry['version'] != version or entry['targetAbi'] != abi or entry['checksum'] != md5 or entry['sourceUrl'] != url:
    raise SystemExit('Tracked manifest does not match package/version/download identity')
(dist/'manifest.json').write_text(json.dumps(manifest,indent=2)+'\n')
provenance={'publicSourceCommit':commit,'publicSourceTree':git('rev-parse','HEAD^{tree}'),'version':version,'targetAbi':abi,'zipMd5':md5,'zipSha256':sha,'dllSha256':dll_digest,'verification':gates,'retainedBinary':bool(retained),'originalSourceCommit':retained['originalSourceCommit'] if retained else commit}
(dist/'provenance.json').write_text(json.dumps(provenance,indent=2)+'\n')
print(json.dumps(provenance,indent=2))
