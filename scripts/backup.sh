#!/usr/bin/env bash
# Create a PostgreSQL backup (custom format, compressed) in ./backups.
# Everything ContextColony knows lives in Postgres; cloned repositories in the colony-data
# volume are a cache and are re-cloned automatically.
#
# Usage: scripts/backup.sh [output-file]
#   Cron example (daily at 03:00, keep 14 days):
#   0 3 * * * cd /opt/contextcolony && scripts/backup.sh && find backups -name '*.dump' -mtime +14 -delete
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

COMPOSE=(docker compose)
if [[ -n "${COMPOSE_FILES:-}" ]]; then
  # e.g. COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml"
  for f in $COMPOSE_FILES; do COMPOSE+=(-f "$f"); done
fi

mkdir -p backups
OUT="${1:-backups/contextcolony-$(date -u +%Y%m%dT%H%M%SZ).dump}"

echo "==> Writing backup to $OUT"
# Variables are expanded inside the postgres container (its own POSTGRES_USER/POSTGRES_DB).
# shellcheck disable=SC2016
"${COMPOSE[@]}" exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc --no-owner --no-privileges' > "$OUT.partial"
mv "$OUT.partial" "$OUT"

SIZE="$(du -h "$OUT" | cut -f1)"
echo "==> Backup complete: $OUT ($SIZE)"
