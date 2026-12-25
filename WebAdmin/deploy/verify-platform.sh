#!/bin/bash
# Smoke test for the GB28181 PLATFORM deployment (server + web console)
# Usage: bash verify-platform.sh [port]

PORT="${1:-60501}"
BASE="http://127.0.0.1:${PORT}"
COOKIE="$(mktemp)"
trap 'rm -f "$COOKIE"' EXIT
ADMIN_USER="${GB_ADMIN_USER:-admin}"
ADMIN_PASSWORD="${GB_ADMIN_PASSWORD:-admin123}"

echo "=== login ==="
curl -s -m 15 -c "$COOKIE" -X POST -H 'Content-Type: application/json' \
  -d "{\"username\":\"${ADMIN_USER}\",\"password\":\"${ADMIN_PASSWORD}\"}" \
  "${BASE}/admin/api/auth/login"
echo

echo "=== platform containers ==="
docker ps -a --filter name=gb28181-test-server --format '{{.Names}} | {{.Status}} | {{.Ports}}'
docker ps -a --filter name=webadmin --format '{{.Names}} | {{.Status}} | {{.Ports}}'

echo
echo "=== console static (served by WebAdmin) ==="
for p in / /login.html /main.html /pages/dashboard.html /pages/device.html /pages/device-log.html /pages/playback.html \
         /pages/event.html /pages/media.html \
         /assets/css/shell.css /assets/css/admin.css /assets/js/api.js /assets/js/page.js \
         /assets/common/js/jquery-1.12.4.js /config/appsettings.js /wiki/ /favicon.ico; do
  code=$(curl -s -o /dev/null -w '%{http_code}' -m 15 "${BASE}${p}")
  printf '  %-40s -> %s\n' "$p" "$code"
done

echo
echo "=== api (proxied by WebAdmin) ==="
post() {
  printf '  %-42s ' "$1"
  curl -s -m 45 -b "$COOKIE" -X POST -H 'Content-Type: application/json' -d "$2" "${BASE}/open/v1$1"
  echo
}
post "/VideoSession/KeepAlive" '{"hdr":{},"gbid":""}'
post "/PtzControl/PtzDirect" '{"xyz":{"X":0,"Y":4,"Z":0},"speed":3,"deviceid":"99999999999999999999"}'
post "/DeviceFeature/GetRegisteredDevices" '{}'
post "/MediaServer/ListMediaServers" '{}'
post "/MediaServer/GetActiveMediaServer" '{}'

echo
echo "=== server log (tail 20) ==="
docker logs --tail 20 gb28181-test-server 2>&1

echo
echo "=== web log (tail 20) ==="
docker logs --tail 20 webadmin 2>&1

echo
echo "=== platform verify done ==="
echo "Built-in media is available by default; third-party media servers can be configured in the console"
echo "  System Settings -> Media Servers"
echo "Simulator (test only): deploy-simulator.ps1"
