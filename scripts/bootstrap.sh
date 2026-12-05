#!/usr/bin/env bash
# ContextColony bootstrap (macOS / Linux / WSL / Git Bash).
#   - checks Docker and Docker Compose v2
#   - creates .env from .env.example with a random Postgres password (if .env is missing)
#   - builds and starts the stack, waits until /health/ready answers
#
# Usage: scripts/bootstrap.sh [--no-build] [--profile <name>]...
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

BUILD_FLAG="--build"
PROFILES=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --no-build) BUILD_FLAG=""; shift ;;
    --profile) PROFILES+=("--profile" "${2:?--profile needs a value}"); shift 2 ;;
    -h|--help) sed -n '2,8p' "$0"; exit 0 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

info()  { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
warn()  { printf '\033[1;33mWARN:\033[0m %s\n' "$*" >&2; }
fail()  { printf '\033[1;31mERROR:\033[0m %s\n' "$*" >&2; exit 1; }

command -v docker >/dev/null 2>&1 || fail "Docker is not installed. Install Docker Desktop (Windows/macOS) or Docker Engine (Linux)."
docker info >/dev/null 2>&1 || fail "Docker is installed but not running (or you lack permission). Start Docker and retry."
docker compose version >/dev/null 2>&1 || fail "Docker Compose v2 is required ('docker compose'). Update Docker."

random_password() {
  # 32 alphanumeric characters (safe inside a connection string).
  if command -v openssl >/dev/null 2>&1; then
    openssl rand -base64 48 | tr -dc 'A-Za-z0-9' | head -c 32
  else
    LC_ALL=C tr -dc 'A-Za-z0-9' </dev/urandom | head -c 32
  fi
}

if [[ ! -f .env ]]; then
  [[ -f .env.example ]] || fail ".env.example not found in $ROOT_DIR"
  info "Creating .env from .env.example with a random POSTGRES_PASSWORD"
  pw="$(random_password)"
  sed "s/^POSTGRES_PASSWORD=.*/POSTGRES_PASSWORD=${pw}/" .env.example > .env
  chmod 600 .env 2>/dev/null || true
else
  info ".env already exists — keeping it"
fi

# Read a value from .env (last assignment wins), falling back to a default.
env_value() {
  local v
  v="$(grep -E "^$1=" .env | tail -n 1 | cut -d= -f2- | tr -d '\r' || true)"
  printf '%s' "${v:-$2}"
}
PORT="$(env_value CONTEXTCOLONY_PORT 8080)"
PUBLIC_URL="$(env_value CONTEXTCOLONY_PUBLIC_URL "http://localhost:${PORT}")"

info "Starting ContextColony (first build can take several minutes)"
# shellcheck disable=SC2086 # BUILD_FLAG is intentionally word-split (may be empty)
docker compose "${PROFILES[@]}" up -d $BUILD_FLAG

info "Waiting for http://localhost:${PORT}/health/ready"
deadline=$((SECONDS + 300))
until curl -fsS "http://localhost:${PORT}/health/ready" >/dev/null 2>&1; do
  if (( SECONDS > deadline )); then
    warn "ContextColony did not become ready within 5 minutes. Recent logs:"
    docker compose logs --tail 50 contextcolony >&2 || true
    exit 1
  fi
  sleep 3
done

cat <<MSG

  ContextColony is running.

  Dashboard:   ${PUBLIC_URL}
  MCP (HTTP):  ${PUBLIC_URL}/mcp

  Next steps
    1. Open the dashboard and complete onboarding (admin account + workspace).
    2. Register repositories. The bundled demo ecosystem is mounted at /repos:
         /repos/storefront-web  /repos/orders-api  /repos/catalog-service  /repos/billing-worker
    3. Create an agent key (Agents page) and connect Claude Code:
         claude mcp add --transport http contextcolony ${PUBLIC_URL}/mcp \\
           --header "Authorization: Bearer <YOUR_API_KEY>"
       More options: integrations/README.md
    4. Fully-local AI models (optional):  docker compose --profile ollama up -d

  Logs:  docker compose logs -f contextcolony
  Stop:  docker compose down        (data is kept in Docker volumes)

MSG
