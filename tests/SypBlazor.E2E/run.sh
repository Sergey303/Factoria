#!/usr/bin/env bash
set -euo pipefail
REPO="$(cd "$(dirname "$0")/../.." && pwd)"
OUTPUT="$(mktemp -d -t factoria-sypblazor-e2e-XXXXXXXX)"
PORT="${E2E_PORT:-$(python3 -c 'import socket; sock=socket.socket(); sock.bind(("127.0.0.1",0)); print(sock.getsockname()[1]); sock.close()')}"
URL="http://127.0.0.1:$PORT"
cd "$REPO"
dotnet publish src/SypBlazor/SypBlazor.csproj -c Release -o "$OUTPUT/app" -v:q > "$OUTPUT/publish.log" 2>&1
python3 tests/SypBlazor.E2E/make-fixture.py "$OUTPUT"
(
  cd "$OUTPUT/app"
  ASPNETCORE_URLS="$URL" ASPNETCORE_ENVIRONMENT=Development exec dotnet SypBlazor.dll
) > "$OUTPUT/server.log" 2>&1 &
server_pid=$!
trap 'kill "$server_pid" 2>/dev/null || true; wait "$server_pid" 2>/dev/null || true' EXIT
ready=no
for attempt in $(seq 1 40); do
  if curl -fsS "$URL/index/e2e-alice" -o /dev/null 2>/dev/null; then ready=yes; break; fi
  sleep 0.5
done
if [[ "$ready" != yes ]]; then
  echo 'SypBlazor failed to start:'; tail -30 "$OUTPUT/server.log"; exit 1
fi
NODE_PATH="$(npm root -g)" node tests/SypBlazor.E2E/browser-e2e.js "$URL" "$OUTPUT"
echo "Evidence (temporary synthetic data): $OUTPUT"
