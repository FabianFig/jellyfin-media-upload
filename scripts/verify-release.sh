#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
[[ -z "$(git status --porcelain)" ]] || { echo 'Verification requires a clean commit'; exit 1; }
commit="$(git rev-parse HEAD)"
mkdir -p .test-artifacts
# Initialise a fresh cache volume for the caller's UID, including hosted runners.
docker run --rm --cpus=1 -v mediaupload-nuget:/packages mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd chown "$(id -u):$(id -g)" /packages
python3 scripts/verify-provenance.py
node scripts/verify-js.mjs
node --check Jellyfin.Plugin.MediaUpload/Web/uploadPage.js
node --check Jellyfin.Plugin.MediaUpload/Configuration/configPage.js
docker run --rm --cpus=2 -u "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget -v mediaupload-nuget:/tmp/nuget -v "$root:/src" -w /src mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd bash -c 'dotnet restore Jellyfin.Plugin.MediaUpload.slnx --locked-mode && dotnet build Jellyfin.Plugin.MediaUpload.slnx -c Release --no-restore -warnaserror && dotnet test Jellyfin.Plugin.MediaUpload.Tests -c Release --no-build'
scripts/run-fault-tests.sh
python3 scripts/test-upgrade.py
RUN_LARGE=1 scripts/run-integration-tests.sh
[[ "$(git rev-parse HEAD)" == "$commit" && -z "$(git status --porcelain)" ]] || { echo 'Source changed during verification'; exit 1; }
python3 - "$commit" <<'PY'
import json, sys
from pathlib import Path
Path('.test-artifacts/gates.json').write_text(json.dumps(dict(commit=sys.argv[1],unit=True,fault=True,upgrade=True,integration=True,browser=True,large=True),indent=2)+'\n')
PY
