#!/usr/bin/env python3
"""Check retained implementation hashes and catalogue identity without rebuilding it."""
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET
import zipfile

root = Path(__file__).resolve().parents[1]
props = ET.parse(root / 'Directory.Build.props')
version = props.findtext('.//Version')
abi = props.findtext('.//TargetAbi')
manifest, = json.loads((root / 'manifest.json').read_text())
entry = manifest['versions'][0]
assert manifest['guid'] == 'c4f8a2d1-9e3b-4c6f-a712-8b3d5e91f042'
assert manifest['owner'] == 'Fabian Figueroa'
assert entry['version'] == version and entry['targetAbi'] == abi
assert entry['sourceUrl'] == f'https://github.com/FabianFig/jellyfin-media-upload/releases/download/v{version}/MediaUpload_{version}.zip'
if version == '1.1.0.0':
    original = json.loads((root / 'docs/release-1.1.0.0-provenance.json').read_text())
    for filename, digest in original['pluginSourceFiles'].items():
        assert hashlib.sha256((root / filename).read_bytes()).hexdigest() == digest, filename
    assert entry['checksum'] == '8ada913aeab66510af0fc2e52ba274a3'
    archive = root / '.test-artifacts/approved/MediaUpload_1.1.0.0.zip'
    if archive.exists():
        data = archive.read_bytes()
        assert hashlib.sha256(data).hexdigest() == original['zipSha256']
        assert hashlib.md5(data).hexdigest() == entry['checksum']
        with zipfile.ZipFile(archive) as z:
            assert set(z.namelist()) == {'Jellyfin.Plugin.MediaUpload.dll', 'meta.json', 'LICENSE', 'NOTICE'}
            assert z.testzip() is None
            metadata = json.loads(z.read('meta.json'))
            assert metadata['version'] == version and metadata['targetAbi'] == abi
            assert hashlib.sha256(z.read('Jellyfin.Plugin.MediaUpload.dll')).hexdigest() == original['dllSha256']
print('Catalogue identity and retained source provenance verified.')
