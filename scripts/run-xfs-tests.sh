#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
mkdir -p "$root/.test-artifacts"
image_file="$(mktemp "$root/.test-artifacts/xfs-XXXXXXXX.img")"
trap 'rm -f "$image_file"' EXIT
truncate -s 8G "$image_file"
mkfs.xfs -f "$image_file"
docker run --rm --init --privileged --cpus=2 --ulimit core=0 -e HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget -v mediaupload-nuget:/tmp/nuget -v "$root:/src" -v "$image_file:/test-xfs.img" -w /src mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd bash -c '
set -e
mkdir /tmp/mu-xfs
mount -o loop /test-xfs.img /tmp/mu-xfs
trap "umount -l /tmp/mu-xfs/boundary 2>/dev/null || true; umount -l /tmp/mu-xfs" EXIT
chown 1000:1000 /tmp/mu-xfs
setpriv --reuid=1000 --regid=1000 --clear-groups env TMPDIR=/tmp/mu-xfs dotnet test Jellyfin.Plugin.MediaUpload.Tests -c Release
setpriv --reuid=1000 --regid=1000 --clear-groups dotnet build Jellyfin.Plugin.MediaUpload.FaultTests -c Release
mkdir /tmp/mu-xfs/source /tmp/mu-xfs/boundary
chown 1000:1000 /tmp/mu-xfs/source /tmp/mu-xfs/boundary
mount --bind /tmp/mu-xfs/source /tmp/mu-xfs/boundary
setpriv --reuid=1000 --regid=1000 --clear-groups dotnet Jellyfin.Plugin.MediaUpload.FaultTests/bin/Release/net10.0/Jellyfin.Plugin.MediaUpload.FaultTests.dll /tmp/mu-xfs boundary
'
