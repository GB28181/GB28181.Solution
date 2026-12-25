#!/bin/bash
# Smoke test for the GB28181 SIMULATOR deployment (independent project)
# Usage: bash verify-simulator.sh [device-id] [api-base]
#   device-id default 34020000001320000001
#   api-base  default http://192.168.197.31:60501

DEVICE_ID="${1:-34020000001320000001}"
API_BASE="${2:-http://192.168.197.31:60501}"
COOKIE="$(mktemp)"
trap 'rm -f "$COOKIE"' EXIT
ADMIN_USER="${GB_ADMIN_USER:-admin}"
ADMIN_PASSWORD="${GB_ADMIN_PASSWORD:-admin123}"

echo "=== login ==="
curl -s -m 15 -c "$COOKIE" -X POST -H 'Content-Type: application/json' \
  -d "{\"username\":\"${ADMIN_USER}\",\"password\":\"${ADMIN_PASSWORD}\"}" \
  "${API_BASE}/admin/api/auth/login"
echo

echo "=== simulator container (project gb28181sim) ==="
docker ps -a --filter name=gb28181-sim-simulator --format '{{.Names}} | {{.Status}} | {{.Ports}}'

echo
echo "=== wait for registration (device must be online first) ==="
READY=no
for i in 1 2 3 4 5; do
  resp=$(curl -s -m 15 -b "$COOKIE" -X POST -H 'Content-Type: application/json' \
    -d "{\"deviceid\":\"${DEVICE_ID}\"}" "${API_BASE}/open/v1/DeviceFeature/DeviceStateQuery")
  case "$resp" in
    *ONLINE*) echo "  device ONLINE (attempt $i)"; READY=yes; break;;
    *) echo "  not registered yet (attempt $i)"; sleep 8;;
  esac
done
[ "$READY" = "no" ] && echo "  WARNING: device still not online"

echo
echo "=== catalog (simulator should answer) ==="
curl -s -m 45 -b "$COOKIE" -X POST -H 'Content-Type: application/json' \
  -d "{\"deviceid\":\"${DEVICE_ID}\"}" "${API_BASE}/open/v1/DeviceCatalog/DeviceCatalogQuery"
echo

echo
echo "=== simulator log (tail 20) ==="
docker logs --tail 20 gb28181-sim-simulator 2>&1

echo
echo "=== simulator verify done ==="
