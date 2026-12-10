#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
image="mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd"
docker run --rm --cpus=2 -u "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget -v mediaupload-nuget:/tmp/nuget -v "$root:/src" -w /src "$image" dotnet build Jellyfin.Plugin.MediaUpload.FaultTests -c Release --nologo
run_id="$(date +%s)-$$"
for point in ChunkDataBeforeMetadata AfterPreparingPersisted PartialPreparation BeforePreparedPersisted AfterPublishingPersistedBeforeRename AfterPublishBeforeReceipt AfterReceiptBeforeCleanup CollisionRename ReceiptDuringPersistence; do
  test_root="/src/.test-artifacts/fault-$run_id-$point"
  set +e
  docker run --rm --init --cpus=2 --ulimit core=0 -u "$(id -u):$(id -g)" -v "$root:/src" -w /src "$image" dotnet Jellyfin.Plugin.MediaUpload.FaultTests/bin/Release/net10.0/Jellyfin.Plugin.MediaUpload.FaultTests.dll "$test_root" "$point"
  code=$?
  set -e
  if [[ "$code" != 137 ]]; then echo "Expected SIGKILL at $point, got $code"; exit 1; fi
  docker run --rm --cpus=2 -u "$(id -u):$(id -g)" -v "$root:/src" -w /src "$image" dotnet Jellyfin.Plugin.MediaUpload.FaultTests/bin/Release/net10.0/Jellyfin.Plugin.MediaUpload.FaultTests.dll "$test_root" recover
done
