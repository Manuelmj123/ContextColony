#!/usr/bin/env bash
# Upgrade ContextColony.
#   - From source:  pulls the latest code (if this is a git checkout) and rebuilds the image.
#   - From a published image (CONTEXTCOLONY_IMAGE=ghcr.io/...): pulls the new image.
# Database migrations are applied automatically when the API starts.
# A backup is taken first unless --skip-backup is given.
#
# Usage: scripts/upgrade.sh [--skip-backup] [--prod]
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

SKIP_BACKUP=false
COMPOSE=(docker compose)
for arg in "$@"; do
  case "$arg" in
    --skip-backup) SKIP_BACKUP=true ;;
    --prod) COMPOSE=(docker compose -f docker-compose.yml -f docker-compose.prod.yml); export COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml" ;;
    *) echo "Unknown argument: $arg" >&2; exit 2 ;;
  esac
done

if [[ "$SKIP_BACKUP" != true ]] && [[ -n "$("${COMPOSE[@]}" ps --status running -q postgres 2>/dev/null || true)" ]]; then
  bash "$ROOT_DIR/scripts/backup.sh"
fi

IMAGE="$(grep -E '^CONTEXTCOLONY_IMAGE=' .env 2>/dev/null | tail -n 1 | cut -d= -f2- | tr -d '\r' || true)"
IMAGE="${IMAGE:-contextcolony:local}"

if [[ "$IMAGE" == *":local" ]]; then
  if [[ -d .git ]]; then
    echo "==> Pulling latest source"
    git pull --ff-only
  fi
  echo "==> Rebuilding image $IMAGE"
  "${COMPOSE[@]}" build contextcolony
  "${COMPOSE[@]}" pull --ignore-buildable
else
  echo "==> Pulling images ($IMAGE)"
  "${COMPOSE[@]}" pull
fi

echo "==> Restarting services"
"${COMPOSE[@]}" up -d --remove-orphans

echo "==> Waiting for readiness"
bash "$ROOT_DIR/scripts/smoke-test.sh"
echo "==> Upgrade complete."
