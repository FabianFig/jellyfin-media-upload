#!/usr/bin/env python3
"""Generate a Jellyfin plugin repository manifest.json for a packaged release ZIP."""

import argparse
from urllib.parse import urlparse
import hashlib
import json
import xml.etree.ElementTree as ET
import zipfile
from datetime import datetime, timezone
from pathlib import Path


def md5_file(path: Path) -> str:
    h = hashlib.md5()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate Jellyfin plugin repository manifest.json")
    parser.add_argument("--zip", required=True, type=Path, help="Path to plugin release ZIP archive")
    parser.add_argument("--version", default=None, help="4-part plugin version string")
    parser.add_argument("--target-abi", default=None, help="Target Jellyfin server ABI")
    parser.add_argument("--source-url", required=True, help="Download URL for the ZIP archive")
    parser.add_argument("--changelog", default="Release candidate", help="Version changelog text")
    parser.add_argument("--output", required=True, type=Path, help="Output manifest.json path")
    args = parser.parse_args()

    props = ET.parse(Path(__file__).resolve().parents[1] / "Directory.Build.props")
    version = props.findtext(".//Version")
    abi = props.findtext(".//TargetAbi")
    if (args.version and args.version != version) or (args.target_abi and args.target_abi != abi):
        parser.error("Version must match Directory.Build.props")
    with zipfile.ZipFile(args.zip) as archive:
        meta = json.loads(archive.read("meta.json"))
    if meta["version"] != version or meta["targetAbi"] != abi:
        parser.error("Package metadata is inconsistent")
    if urlparse(args.source_url).scheme != "https" or not urlparse(args.source_url).netloc:
        parser.error("Source URL must be absolute HTTPS")
    args.version, args.target_abi = version, abi
    checksum = md5_file(args.zip)
    timestamp = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    manifest = [
        {
            "guid": "c4f8a2d1-9e3b-4c6f-a712-8b3d5e91f042",
            "name": "Media Upload",
            "description": (
                "Native Jellyfin administrator plugin for uploading single movies with zero or more "
                "accompanying subtitle files over resumable chunked HTTP requests."
            ),
            "overview": "Upload a movie and accompanying subtitle files directly into approved movie libraries.",
            "owner": "Fabian Figueroa",
            "category": "General",
            "imageUrl": "https://raw.githubusercontent.com/FabianFig/jellyfin-media-upload/main/assets/catalogue.png",
            "versions": [
                {
                    "version": args.version,
                    "changelog": args.changelog,
                    "targetAbi": args.target_abi,
                    "sourceUrl": args.source_url,
                    "checksum": checksum,
                    "timestamp": timestamp,
                }
            ],
        }
    ]

    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {args.output} (checksum={checksum})")


if __name__ == "__main__":
    main()
