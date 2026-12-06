#!/usr/bin/env bash
# Reset the database to the clean demo state before UAT or the defense (PRD §11.1 Day 7).
# Drops and recreates the database; the API then re-runs the migrations, the rig seed
# (zones, equipment, devices, demo rule durations) and creates the bootstrap admin.
# Takes a backup first. Everything else is deleted: readings, alerts, work orders, users.
#
#   scripts/reset-demo.sh            asks before deleting
#   scripts/reset-demo.sh --yes      no question (scripted rehearsal)
#
# After the reset: re-issue device credentials only if the broker's passwd file was
# also reset; the devices table keeps no MQTT passwords (scripts/mqtt-add-device.sh).
source "$(dirname "$0")/lib.sh"
load_env

if [ "${1:-}" != "--yes" ]; then
  read -r -p "This deletes ALL data in '$POSTGRES_DB' (a backup is taken first). Type RESET to go on: " answer
  [ "$answer" = "RESET" ] || die "Cancelled."
fi

info "Backing up first"
scripts/backup-db.sh

info "Stopping the API"
docker compose stop api

info "Recreating database $POSTGRES_DB"
docker compose exec -T db psql -U "$POSTGRES_USER" -d postgres -v ON_ERROR_STOP=1 \
  -c "DROP DATABASE IF EXISTS \"$POSTGRES_DB\" WITH (FORCE);" \
  -c "CREATE DATABASE \"$POSTGRES_DB\" OWNER \"$POSTGRES_USER\";"

info "Starting the API (migrations + seed + bootstrap admin)"
docker compose start api
# The aspnet image has no curl/wget: wait for the admin the API seeds after migrating.
for _ in $(seq 1 30); do
  if [ "$(docker compose exec -T db psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atc \
        "SELECT count(*) FROM users WHERE role = 'ADMIN'" 2>/dev/null | tr -d '\r')" = "1" ]; then
    info "Done. Sign in as $BOOTSTRAP_ADMIN_EMAIL, then re-create the UAT accounts."
    exit 0
  fi
  sleep 2
done
die "The API did not finish starting in 60 s. Check: docker compose logs api"
