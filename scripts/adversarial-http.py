#!/usr/bin/env python3
"""Assertions against ONLY the disposable run-integration-tests Jellyfin instance."""
import hashlib
import secrets
import json
import os
from pathlib import Path
import socket
import subprocess
import time
import urllib.request
import urllib.error

base = 'http://127.0.0.1:18096'
media = Path(__file__).resolve().parents[1] / '.test-artifacts/live/media-movies'
container = 'jf-mu-public-test-jellyfin'

def request(method, path, body=None, token=None, headers=None):
    hdr = {'Authorization': 'MediaBrowser Client="Regression", Device="CLI", DeviceId="regression", Version="1.1"'}
    if token:
        hdr['Authorization'] += f', Token="{token}"'
    if isinstance(body, (dict, list)):
        body = json.dumps(body).encode()
        hdr['Content-Type'] = 'application/json'
    hdr.update(headers or {})
    req = urllib.request.Request(base + path, data=body, headers=hdr, method=method)
    try:
        result = urllib.request.urlopen(req, timeout=20)
    except urllib.error.HTTPError as e:
        result = e
    with result:
        data = result.read()
        try:
            parsed = json.loads(data) if data else None
        except ValueError:
            parsed = None
        return result.status, parsed

def login(name, password):
    status, body = request('POST', '/Users/AuthenticateByName', {'Username': name, 'Pw': password})
    assert status == 200
    return body['AccessToken']

def wait_until(fn):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        try:
            if fn(): return
        except (OSError, urllib.error.URLError): pass
        time.sleep(.1)
    raise AssertionError('Timed out waiting for isolated fault boundary')

admin = login(os.environ['JELLYFIN_ADMIN_USER'], os.environ['JELLYFIN_ADMIN_PASS'])
viewer = login(os.environ['JELLYFIN_VIEWER_USER'], os.environ['JELLYFIN_VIEWER_PASS'])
other_password = secrets.token_hex(24)
status, other = request('POST', '/Users/New', {'Name': 'otheradmin-' + str(os.getpid()), 'Password': other_password}, admin)
assert status == 200, (status, other)
other['Policy']['IsAdministrator'] = True
assert request('POST', '/Users/' + other['Id'] + '/Policy', other['Policy'], admin)[0] == 204
other_token = login('otheradmin-' + str(os.getpid()), other_password)
assert request('POST', '/Auth/Keys?app=upload-regression', token=admin)[0] in (200, 204)
keys = request('GET', '/Auth/Keys', token=admin)[1]['Items']
key = next(k['AccessToken'] for k in keys if k['AppName'] == 'upload-regression')
dest = next(d for d in request('GET', '/MediaUpload/Bootstrap', token=admin)[1]['destinations'] if d['libraryName'] == 'Movies')
data = b'R' * (16 * 1024 * 1024)
payload = {'destinationId': dest['destinationId'], 'folderName': 'Adversarial Fault ' + str(os.getpid()) + ' (2026)', 'files': [
    {'clientKey': 'v', 'fileName': 'Fault.2026.mkv', 'sizeBytes': len(data), 'fingerprint': hashlib.sha256(data).hexdigest()}]}
status, session = request('POST', '/MediaUpload/Sessions', payload, admin)
assert status == 200, (status, session)
path = '/MediaUpload/Sessions/' + session['batchId']
routes = [('GET', '/MediaUpload/Bootstrap', None), ('GET', '/MediaUpload/Settings', None),
          ('PUT', '/MediaUpload/Settings', {}), ('POST', '/MediaUpload/Plan', payload),
          ('POST', '/MediaUpload/Sessions', payload), ('GET', '/MediaUpload/Sessions', None),
          ('GET', path, None), ('GET', path + '/Files/f0/Checksums', None),
          ('PATCH', path + '/Files/f0', b'R'), ('PUT', path + '/Files/f0', b'R'),
          ('POST', path + '/Finalise', None), ('DELETE', path, None)]
for method, url, body in routes:
    for token, expected in [(None, 401), (viewer, 403), (key, 403)]:
        status = request(method, url, body, token)[0]
        assert status == expected, (method, url, expected, status)
    if url.startswith(path):
        assert request(method, url, body, other_token)[0] == 403
assert not any(s['batchId'] == session['batchId'] for s in request('GET', '/MediaUpload/Sessions', token=other_token)[1]['sessions'])
print('LIVE_AUTH_MATRIX_OK anonymous/viewer/API-key/all routes; two-admin isolation', flush=True)
for files in [[None], [], [{'clientKey':'v', 'fileName':'x.mkv','sizeBytes':1, 'fingerprint':'bad'}]]:
    assert request('POST', '/MediaUpload/Sessions', {**payload, 'folderName':'Invalid', 'files':files}, admin)[0] in (400, 507)
chunk = data[:8 * 1024 * 1024]
headers = {'Content-Range': f'bytes 0-{len(chunk)-1}/{len(data)}', 'Content-Type': 'application/octet-stream'}
for digest in [None, 'bad', 'z' * 64, '0' * 64]:
    status = request('PATCH', path + '/Files/f0', chunk, admin, {**headers, **({'X-MediaUpload-Chunk-Sha256':digest} if digest is not None else {})})[0]
    assert status in (400, 422), (digest, status)
assert request('GET', path, token=admin)[1]['committedBytes'] == 0
# A warm library must discover another movie and subtitles through targeted refresh.
sample = (media.parent / 'sample.mp4').read_bytes()
long_name = 'س' * 118 + '.2026.mp4'
warm = {**payload, 'folderName':'Targeted Unicode ' + str(os.getpid()) + ' (2026)', 'files':[
    {'clientKey':'v','fileName':long_name,'sizeBytes':len(sample),'fingerprint':hashlib.sha256(sample).hexdigest()},
    {'clientKey':'s','fileName':'caption.ar.forced.sdh.srt','sizeBytes':len(b'1\n00:00:00,100 --> 00:00:01,500\nTest\n'),'fingerprint':hashlib.sha256(b'1\n00:00:00,100 --> 00:00:01,500\nTest\n').hexdigest()}]}
code, warm_session = request('POST','/MediaUpload/Sessions',warm,admin)
assert code == 200, (code,warm_session)
warm_path = '/MediaUpload/Sessions/' + warm_session['batchId']
for f, content in zip(warm_session['files'], [sample,b'1\n00:00:00,100 --> 00:00:01,500\nTest\n']):
    assert len(f['targetFileName'].encode()) <= 255
    h = {'Content-Type':'application/octet-stream', 'Content-Range':f'bytes 0-{len(content)-1}/{len(content)}','X-MediaUpload-Chunk-Sha256':hashlib.sha256(content).hexdigest()}
    result = request('PATCH',warm_path+'/Files/'+f['fileId'],content,admin,h)
    assert result[0] == 200, result
code, fin = request('POST',warm_path+'/Finalise',token=admin)
assert code == 200 and fin['filesFinalised'], (code,fin)
assert fin['libraryRefreshStatus'] == 'Triggered', fin
print('LIVE_TARGETED_UNICODE_OK warm collection discovery, long shared Unicode stem, external subtitle', flush=True)
# Send only half a chunk directly so proxy request buffering cannot mask the boundary.
sock = socket.create_connection(('127.0.0.1', 18096), timeout=5)
raw = (f'PATCH {path}/Files/f0 HTTP/1.1\r\nHost: localhost\r\nAuthorization: MediaBrowser Token="{admin}"\r\n'
       f'Content-Length: {len(chunk)}\r\nContent-Range: bytes 0-{len(chunk)-1}/{len(data)}\r\n'
       f'X-MediaUpload-Chunk-Sha256: {hashlib.sha256(chunk).hexdigest()}\r\n\r\n').encode()
sock.sendall(raw + chunk[:4 * 1024 * 1024])
part = media / '.grab/jellyfin-media-upload' / session['batchId'] / 'files/f0.part'
wait_until(lambda: part.stat().st_size > 0)
subprocess.run(['docker', 'kill', '--signal', 'KILL', container], check=True, stdout=subprocess.DEVNULL)
sock.close()
subprocess.run(['docker', 'start', container], check=True, stdout=subprocess.DEVNULL)
wait_until(lambda: request('GET', '/System/Info/Public')[0] == 200)
wait_until(lambda: request('GET', path, token=admin)[0] == 200)
assert request('GET', path, token=admin)[1]['committedBytes'] == part.stat().st_size == 0
assert request('PATCH', path + '/Files/f0', chunk, admin, {**headers, 'X-MediaUpload-Chunk-Sha256':hashlib.sha256(chunk).hexdigest()})[0] == 200
assert request('DELETE', path, token=admin)[0] == 204
print('LIVE_SIGKILL_MID_CHUNK_OK recovered zero durable offset, retry, cancel', flush=True)
