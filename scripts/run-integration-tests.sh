#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK_DIR="${REPO_ROOT}/.test-artifacts/live"
NET_NAME="jf-mu-public-test-net"
JF_CONTAINER="jf-mu-public-test-jellyfin"
NGINX_CONTAINER="jf-mu-public-test-nginx"
JF_IMAGE="jellyfin/jellyfin@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771"
NGINX_IMAGE="nginx@sha256:7fc0fb4af7bf006aeb31aea88069976060f8f0a0a86b667126742cc17f4e31ae"
DOTNET_IMAGE="mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd"

DIRECT_PORT="18096"
PROXY_PORT="18080"
ADMIN_USER="testadmin"
ADMIN_PASS="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
VIEWER_USER="testviewer"
VIEWER_PASS="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
RUN_LARGE="${RUN_LARGE:-1}"
export JELLYFIN_ADMIN_USER="$ADMIN_USER" JELLYFIN_ADMIN_PASS="$ADMIN_PASS"
export JELLYFIN_VIEWER_USER="$VIEWER_USER" JELLYFIN_VIEWER_PASS="$VIEWER_PASS"

cleanup() {
  docker rm -f "${NGINX_CONTAINER}" "${JF_CONTAINER}" >/dev/null 2>&1 || true
  docker network rm "${NET_NAME}" >/dev/null 2>&1 || true
  rm -rf "${WORK_DIR}/media-movies" "${WORK_DIR}/media-arabic" "${WORK_DIR}/media-shows" "${WORK_DIR}/storage-media" \
         "${WORK_DIR}/jf-config" "${WORK_DIR}/jf-cache" "${WORK_DIR}/browser-fixtures" "${WORK_DIR}/restart-state.json" \
         "${WORK_DIR}/sample.mp4" "${WORK_DIR}/nginx.conf" 2>/dev/null || true
}
if [[ "${KEEP_TEST:-0}" != "1" ]]; then trap cleanup EXIT; fi

echo "=== Cleaning any prior test containers ==="
cleanup
VERSION="$(python3 -c 'import xml.etree.ElementTree as E; print(E.parse("Directory.Build.props").findtext(".//Version"))')"
mkdir -p "${WORK_DIR}/jf-config/plugins/MediaUpload_${VERSION}" \
         "${WORK_DIR}/jf-cache" \
         "${WORK_DIR}/media-movies" \
         "${WORK_DIR}/media-arabic" \
         "${WORK_DIR}/media-shows" \
         "${WORK_DIR}/storage-media/movies" \
         "${WORK_DIR}/screenshots"

# The disposable roots model the proposed private ingestion permissions.
chmod 0750 "${WORK_DIR}/media-movies" "${WORK_DIR}/media-arabic" "${WORK_DIR}/media-shows"

echo "=== 1. Publishing plugin DLL cleanly in .NET 10 container ==="
docker run --rm --cpus=2 -u "$(id -u):$(id -g)" \
  -e HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget \
  -v mediaupload-nuget:/tmp/nuget \
  -v "${REPO_ROOT}:/src" -w /src \
  "${DOTNET_IMAGE}" \
  dotnet publish Jellyfin.Plugin.MediaUpload/Jellyfin.Plugin.MediaUpload.csproj -c Release -o /src/out

cp "${REPO_ROOT}/out/Jellyfin.Plugin.MediaUpload.dll" "${WORK_DIR}/jf-config/plugins/MediaUpload_${VERSION}/"
cat > "${WORK_DIR}/jf-config/plugins/MediaUpload_${VERSION}/meta.json" <<EOF
{
  "guid": "c4f8a2d1-9e3b-4c6f-a712-8b3d5e91f042",
  "name": "Media Upload",
  "version": "${VERSION}",
  "targetAbi": "12.4.0.0",
  "status": "Active",
  "assemblies": ["Jellyfin.Plugin.MediaUpload.dll"]
}
EOF

# Verify the retained release itself when supplied; source builds still run above.
if [[ "$VERSION" == "1.1.0.0" && -f "$REPO_ROOT/.test-artifacts/approved/MediaUpload_1.1.0.0.zip" ]]; then
  python3 - "$REPO_ROOT" "$WORK_DIR/jf-config/plugins/MediaUpload_$VERSION" <<'PYZIP'
import hashlib, pathlib, sys, zipfile
root, destination = map(pathlib.Path, sys.argv[1:])
archive = root / '.test-artifacts/approved/MediaUpload_1.1.0.0.zip'
assert hashlib.sha256(archive.read_bytes()).hexdigest() == 'c83beb013bbe8477611218bb4334001fed5bd7c88fbd121da49caa4d735d73e3'
with zipfile.ZipFile(archive) as z:
    assert set(z.namelist()) == {'Jellyfin.Plugin.MediaUpload.dll', 'meta.json', 'LICENSE', 'NOTICE'}
    z.extractall(destination)
print('Integration tests use the retained release ZIP.')
PYZIP
fi

echo "=== 2. Generating synthetic valid MP4 fixture ==="
ffmpeg -y -f lavfi -i color=c=blue:s=320x240:d=2 -f lavfi -i anullsrc=r=48000:cl=stereo -t 2 \
  -c:v libx264 -pix_fmt yuv420p -c:a aac -movflags +faststart "${WORK_DIR}/sample.mp4" >/dev/null 2>&1

echo "=== 3. Starting isolated Docker network, Jellyfin 12.4.0, and Nginx (2000m / 90s) ==="
docker network create "${NET_NAME}" >/dev/null

docker run -d --cpus=2 --memory=2g --pids-limit=512 --name "${JF_CONTAINER}" \
  --network "${NET_NAME}" \
  --user "$(id -u):$(id -g)" \
  -p "127.0.0.1:${DIRECT_PORT}:8096" \
  -v "${WORK_DIR}/jf-config:/config" \
  -v "${WORK_DIR}/jf-cache:/cache" \
  -v "${WORK_DIR}/media-movies:/media/movies:rw" \
  -v "${WORK_DIR}/media-arabic:/media/arabicfilms:rw" \
  -v "${WORK_DIR}/media-shows:/media/shows:ro" \
  -v "${WORK_DIR}/storage-media:/data/storage-media:ro" \
  "${JF_IMAGE}" >/dev/null

cat > "${WORK_DIR}/nginx.conf" <<EOF
events {}
http {
  client_max_body_size 2000m;
  client_body_temp_path /tmp/nginx_body 1 2;
  keepalive_timeout 90s;
  proxy_connect_timeout 90s;
  proxy_send_timeout 90s;
  proxy_read_timeout 90s;
  proxy_request_buffering on;

  server {
    listen 80;
    location / {
      proxy_http_version 1.1;
      proxy_set_header Host \$http_host;
      proxy_set_header Upgrade \$http_upgrade;
      proxy_set_header Connection "upgrade";
      proxy_set_header X-Real-IP \$remote_addr;
      proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
      proxy_set_header X-Forwarded-Proto \$scheme;
      proxy_pass http://${JF_CONTAINER}:8096;
    }
  }
}
EOF

docker run -d --name "${NGINX_CONTAINER}" \
  --network "${NET_NAME}" \
  -p "127.0.0.1:${PROXY_PORT}:80" \
  -v "${WORK_DIR}/nginx.conf:/etc/nginx/nginx.conf:ro" \
  "${NGINX_IMAGE}" >/dev/null

echo "=== 4. Waiting for disposable Jellyfin & configuring libraries ==="
READY=0
for i in $(seq 1 60); do
  if curl -sf "http://127.0.0.1:${PROXY_PORT}/Startup/User" >/dev/null 2>&1; then
    READY=1
    echo "Proxy + Jellyfin ready after ${i}s"
    break
  fi
  sleep 1
done
if [[ "${READY}" != "1" ]]; then
  echo "ERROR: Jellyfin via Nginx did not become ready within 60s"
  docker ps -a --filter "name=${JF_CONTAINER}" --filter "name=${NGINX_CONTAINER}"
  docker logs "${JF_CONTAINER}" 2>&1 | tail -n 40 || true
  docker logs "${NGINX_CONTAINER}" 2>&1 | tail -n 40 || true
  exit 1
fi

python3 - <<PY
import urllib.request, json, urllib.parse

base = "http://127.0.0.1:${PROXY_PORT}"
def call(method, path, body=None, token=None):
    headers = {"Authorization": 'MediaBrowser Client="Setup", Device="CLI", DeviceId="setup-1", Version="1.0"'}
    if token:
        headers["Authorization"] = f'MediaBrowser Token="{token}"'
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(base + path, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=20) as r:
        raw = r.read().decode()
        return json.loads(raw) if raw else None

call("GET", "/Startup/User")
call("POST", "/Startup/User", {"Name": "${ADMIN_USER}", "Password": "${ADMIN_PASS}"})
call("POST", "/Startup/Configuration", {"ServerName": "TestJellyfin", "UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
call("POST", "/Startup/Complete")

auth = call("POST", "/Users/AuthenticateByName", {"Username": "${ADMIN_USER}", "Pw": "${ADMIN_PASS}"})
token = auth["AccessToken"]

# Non-admin viewer user
call("POST", "/Users/New", {"Name": "${VIEWER_USER}", "Password": "${VIEWER_PASS}"}, token=token)

# Movies with primary /media/movies + read-only /data/storage-media/movies (mixed writable and read-only paths)
call("POST", "/Library/VirtualFolders?name=" + urllib.parse.quote("Movies") + "&collectionType=movies&paths=" + urllib.parse.quote("/media/movies") + "&refreshLibrary=false", body={"LibraryOptions": {"EnableRealtimeMonitor": False}}, token=token)
call("POST", "/Library/VirtualFolders/Paths?refreshLibrary=false", body={"Name": "Movies", "Path": "/data/storage-media/movies"}, token=token)

# Arabic Films
call("POST", "/Library/VirtualFolders?name=" + urllib.parse.quote("Arabic Films") + "&collectionType=movies&paths=" + urllib.parse.quote("/media/arabicfilms") + "&refreshLibrary=false", body={"LibraryOptions": {"EnableRealtimeMonitor": False}}, token=token)

# Shows (tvshows, read-only)
call("POST", "/Library/VirtualFolders?name=" + urllib.parse.quote("Shows") + "&collectionType=tvshows&paths=" + urllib.parse.quote("/media/shows") + "&refreshLibrary=false", body={"LibraryOptions": {"EnableRealtimeMonitor": False}}, token=token)
# First run must expose no authorized destinations until explicit selection.
assert call("GET", "/MediaUpload/Bootstrap", token=token)["destinations"] == []
settings = call("GET", "/MediaUpload/Settings", token=token)
settings["enabledDestinationIds"] = [loc["destinationId"] for loc in settings["locations"] if loc["isMovieLibrary"] and loc["isWritable"]]
settings.pop("locations")
call("PUT", "/MediaUpload/Settings", settings, token=token)
print("Setup complete: explicit destination authorization verified.")
PY

echo "=== 5. Running C# Integration Tests (API, Security, Indexing, Cancel, Duplicate) ==="
run_int_filter() {
  local filter="$1"
  docker run --rm --cpus=2 --network host -u "$(id -u):$(id -g)" \
    -e HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget \
    -e JELLYFIN_TEST_URL="http://127.0.0.1:${PROXY_PORT}" \
    -e JELLYFIN_ADMIN_USER="${ADMIN_USER}" \
    -e JELLYFIN_ADMIN_PASS="${ADMIN_PASS}" \
    -e JELLYFIN_VIEWER_USER="${VIEWER_USER}" \
    -e JELLYFIN_VIEWER_PASS="${VIEWER_PASS}" \
    -e JELLYFIN_TEST_MOVIES_DIR="/work/media-movies" \
    -e JELLYFIN_TEST_ARABIC_DIR="/work/media-arabic" \
    -e JELLYFIN_SAMPLE_VIDEO="/work/sample.mp4" \
    -e JELLYFIN_RESTART_STATE_FILE="/work/restart-state.json" \
    -e JELLYFIN_LARGE_TEST="${RUN_LARGE}" \
    -v mediaupload-nuget:/tmp/nuget \
    -v "${REPO_ROOT}:/src" -v "${WORK_DIR}:/work" -w /src \
    "${DOTNET_IMAGE}" \
    dotnet test Jellyfin.Plugin.MediaUpload.IntegrationTests/Jellyfin.Plugin.MediaUpload.IntegrationTests.csproj \
    -c Release --no-restore --filter "${filter}" --logger "console;verbosity=detailed" || {
      echo "=== Jellyfin container logs on test failure ==="
      docker logs "${JF_CONTAINER}" 2>&1 | tail -n 80 || true
      return 1
    }
}

# Build integration tests once
docker run --rm --cpus=2 -u "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget -v mediaupload-nuget:/tmp/nuget -v "${REPO_ROOT}:/src" -w /src "${DOTNET_IMAGE}" \
  dotnet build Jellyfin.Plugin.MediaUpload.IntegrationTests/Jellyfin.Plugin.MediaUpload.IntegrationTests.csproj -c Release

run_int_filter "FullyQualifiedName!~RestartRecovery&FullyQualifiedName!~Large_Over_4GiB"

echo "=== 6. Running Server Restart Recovery Integration Test ==="
run_int_filter "RestartRecovery_Part1_UploadFirstChunk"
docker kill --signal KILL "${JF_CONTAINER}" >/dev/null
docker start "${JF_CONTAINER}" >/dev/null
READY=0
for i in $(seq 1 60); do
  if curl -sf "http://127.0.0.1:${PROXY_PORT}/System/Info/Public" >/dev/null 2>&1; then
    READY=1
    sleep 2
    break
  fi
  sleep 1
done
if [[ "${READY}" != "1" ]]; then
  echo "ERROR: Jellyfin did not recover after restart"
  docker logs "${JF_CONTAINER}" 2>&1 | tail -n 40 || true
  exit 1
fi
run_int_filter "RestartRecovery_Part2_VerifyRecoveredAndComplete"

python3 "${REPO_ROOT}/scripts/adversarial-http.py"

if [[ "${RUN_LARGE}" == "1" ]]; then
  echo "=== 7. Running Genuine >4 GiB (4.2 GiB) Transfer + Memory Profiling ==="
  RSS_BEFORE=$(docker exec "${JF_CONTAINER}" sh -c "awk '/VmRSS/{print \$2}' /proc/1/status")
  HWM_BEFORE=$(docker exec "${JF_CONTAINER}" sh -c "awk '/VmHWM/{print \$2}' /proc/1/status")
  (
    MAX_RSS=0
    while docker inspect -f '{{.State.Running}}' "${JF_CONTAINER}" 2>/dev/null | grep -q true; do
      CUR=$(docker exec "${JF_CONTAINER}" sh -c "awk '/VmRSS/{print \$2}' /proc/1/status" 2>/dev/null || echo 0)
      if [[ "${CUR:-0}" -gt "${MAX_RSS}" ]]; then MAX_RSS="${CUR}"; fi
      echo "${MAX_RSS}" > "${WORK_DIR}/peak_rss_kb.txt"
      sleep 1
    done
  ) &
  MON_PID=$!
  run_int_filter "Large_Over_4GiB_Chunked_Upload_Through_Nginx_Succeeds"
  kill "${MON_PID}" 2>/dev/null || true
  wait "${MON_PID}" 2>/dev/null || true
  RSS_AFTER=$(docker exec "${JF_CONTAINER}" sh -c "awk '/VmRSS/{print \$2}' /proc/1/status")
  HWM_AFTER=$(docker exec "${JF_CONTAINER}" sh -c "awk '/VmHWM/{print \$2}' /proc/1/status")
  PEAK_RSS=$(cat "${WORK_DIR}/peak_rss_kb.txt" 2>/dev/null || echo 0)
  echo "MEMORY_PROFILE_KB: rss_before=${RSS_BEFORE} rss_peak=${PEAK_RSS} rss_after=${RSS_AFTER} hwm_before=${HWM_BEFORE} hwm_after=${HWM_AFTER}"
fi

echo "=== 8. Running Playwright Browser E2E (Desktop + Mobile + Screenshots) ==="
if [[ ! -d "${WORK_DIR}/pw/node_modules/playwright-core" ]]; then
  mkdir -p "${WORK_DIR}/pw"
  npm install --prefix "${WORK_DIR}/pw" --no-save playwright-core@1.58.2 >/dev/null 2>&1
fi

JELLYFIN_TEST_URL="http://127.0.0.1:${PROXY_PORT}" \
ADMIN_USER="${ADMIN_USER}" \
ADMIN_PASS="${ADMIN_PASS}" \
JELLYFIN_ADMIN_USER="${ADMIN_USER}" \
JELLYFIN_ADMIN_PASS="${ADMIN_PASS}" \
SCREENSHOT_DIR="${WORK_DIR}/screenshots" \
BROWSER_FIXTURE_DIR="${WORK_DIR}/browser-fixtures" \
PW_MODULE_PATH="${WORK_DIR}/pw/node_modules/playwright-core" \
node "${REPO_ROOT}/scripts/browser-e2e.mjs"

echo "ALL INTEGRATION AND BROWSER TESTS PASSED!"
