#!/usr/bin/env bash
# Restore a backup created by scripts/backup.sh. REPLACES the current database contents.
#
# Usage: scripts/restore.sh <backup-file> [--yes]
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

FILE="${1:-}"
CONFIRM="${2:-}"
[[ -n "$FILE" ]] || { echo "Usage: $0 <backup-file> [--yes]" >&2; exit 2; }
[[ -f "$FILE" ]] || { echo "Backup file not found: $FILE" >&2; exit 1; }

COMPOSE=(docker compose)
if [[ -n "${COMPOSE_FILES:-}" ]]; then
  for f in $COMPOSE_FILES; do COMPOSE+=(-f "$f"); done
fi

if [[ "$CONFIRM" != "--yes" ]]; then
  read -r -p "This will REPLACE all ContextColony data with '$FILE'. Type 'restore' to continue: " answer
  [[ "$answer" == "restore" ]] || { echo "Aborted."; exit 1; }
fi

echo "==> Stopping application containers"
"${COMPOSE[@]}" stop contextcolony worker 2>/dev/null || "${COMPOSE[@]}" stop contextcolony

echo "==> Ensuring postgres is running"
"${COMPOSE[@]}" up -d postgres
for _ in $(seq 1 60); do
  # shellcheck disable=SC2016
  if "${COMPOSE[@]}" exec -T postgres sh -c 'pg_isready -U "$POSTGRES_USER" -d "$POSTGRES_DB"' >/dev/null 2>&1; then break; fi
  sleep 2
done

echo "==> Restoring $FILE"
# shellcheck disable=SC2016
"${COMPOSE[@]}" exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --no-owner --no-privileges --exit-on-error' < "$FILE"

echo "==> Starting ContextColony (pending migrations are applied automatically)"
"${COMPOSE[@]}" up -d contextcolony
echo "==> Restore complete."
