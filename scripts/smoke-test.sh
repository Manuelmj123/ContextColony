#!/usr/bin/env bash
# Minimal end-to-end check of a running ContextColony instance.
#
# Usage: scripts/smoke-test.sh [base-url]      (default: http://localhost:${CONTEXTCOLONY_PORT:-8080})
#   CONTEXTCOLONY_API_KEY=<agent key> additionally checks that /mcp accepts the key.
set -euo pipefail

BASE_URL="${1:-${CONTEXTCOLONY_URL:-http://localhost:${CONTEXTCOLONY_PORT:-8080}}}"
BASE_URL="${BASE_URL%/}"
TIMEOUT="${SMOKE_TIMEOUT_SECONDS:-180}"

pass() { printf '  \033[32mPASS\033[0m %s\n' "$*"; }
fail() { printf '  \033[31mFAIL\033[0m %s\n' "$*" >&2; exit 1; }

echo "Smoke testing $BASE_URL"

deadline=$((SECONDS + TIMEOUT))
until curl -fsS --max-time 5 "$BASE_URL/health/live" >/dev/null 2>&1; do
  (( SECONDS < deadline )) || fail "/health/live did not respond within ${TIMEOUT}s"
  sleep 3
done
pass "/health/live"

until curl -fsS --max-time 5 "$BASE_URL/health/ready" >/dev/null 2>&1; do
  (( SECONDS < deadline )) || fail "/health/ready (database) not ready within ${TIMEOUT}s"
  sleep 3
done
pass "/health/ready"

status="$(curl -fsS --max-time 10 "$BASE_URL/api/setup/status")" || fail "/api/setup/status request failed"
case "$status" in
  *needsSetup*) pass "/api/setup/status -> $status" ;;
  *) fail "/api/setup/status returned unexpected body: $status" ;;
esac

code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 "$BASE_URL/")"
if [[ "$code" == "200" ]]; then pass "dashboard (/) -> 200"; else fail "dashboard (/) returned HTTP $code"; fi

if [[ -n "${CONTEXTCOLONY_API_KEY:-}" ]]; then
  code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 -X POST "$BASE_URL/mcp" \
    -H "Authorization: Bearer $CONTEXTCOLONY_API_KEY" \
    -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
    -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"smoke-test","version":"1.0"}}}')"
  if [[ "$code" == "200" ]]; then pass "MCP initialize with agent key -> 200"; else fail "MCP initialize returned HTTP $code"; fi
else
  code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 -X POST "$BASE_URL/mcp" -H 'Content-Type: application/json' -d '{}')"
  if [[ "$code" == "401" ]]; then pass "MCP rejects anonymous requests (401)"; else fail "MCP without a key returned HTTP $code (expected 401)"; fi
fi

echo "All smoke tests passed."
