#!/usr/bin/env bash
# Nightly PostgreSQL backup (PRD §6.9 step 4). Cron runs it from infra/vm/bootstrap.sh.
# Restore:  docker compose exec -T db pg_restore -U aquawise -d aquawise --clean < FILE
source "$(dirname "$0")/lib.sh"
load_env

dir="${BACKUP_DIR:-/opt/aquawise-backups}"
keep="${BACKUP_KEEP_DAYS:-14}"
mkdir -p "$dir"

file="$dir/aquawise-$(date -u +%Y%m%dT%H%M%SZ).dump"
docker compose exec -T db pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc > "$file.partial"
mv "$file.partial" "$file"
info "Backup written: $file ($(du -h "$file" | cut -f1))"

find "$dir" -name 'aquawise-*.dump' -mtime +"$keep" -delete

# Off-site copy (team drive / object storage). Configure rclone once with
# `rclone config`, then set BACKUP_RCLONE_REMOTE in .env, e.g. gdrive:aquawise-backups
if [ -n "${BACKUP_RCLONE_REMOTE:-}" ] && command -v rclone >/dev/null; then
  rclone copy "$file" "$BACKUP_RCLONE_REMOTE" && info "Copied to $BACKUP_RCLONE_REMOTE"
fi
