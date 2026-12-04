#!/usr/bin/env bash
# Issue (or rotate) the MQTT credential for one node, e.g.:
#   scripts/mqtt-add-device.sh NODE-01
#
# Prints the token ONCE. Put it in firmware/include/secrets.h for that node.
# The broker's passwd file is the authority; the database keeps a SHA-256 of the
# token in devices.mqtt_password_hash for audit (see docs/schema-review.md D-2).
source "$(dirname "$0")/lib.sh"
load_env

code="${1:-}"
valid_device_code "$code" || die "usage: $0 NODE-01   (uppercase letters, digits, dashes)"
[ -f mqtt/config/passwd ] || die "mqtt/config/passwd missing. Run scripts/mqtt-init.sh first."

token="$(openssl rand -hex 16)"     # 128-bit random token, 32 hex chars
mosq_passwd -b /mosquitto/config/passwd "$code" "$token"
reload_broker

# Record the hash if the database is up and the device is registered.
if [ -n "$(docker compose ps -q --status running db 2>/dev/null)" ]; then
  hash="sha256:$(printf '%s' "$token" | openssl dgst -sha256 -r | cut -d' ' -f1)"
  rows="$(docker compose exec -T db psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At \
    -v code="$code" -v hash="$hash" <<'SQL'
UPDATE devices SET mqtt_password_hash = :'hash'
 WHERE device_code = :'code' AND deleted_at IS NULL
RETURNING device_code;
SQL
  )"
  if [ -n "$rows" ]; then info "devices.mqtt_password_hash updated for $code"
  else echo "!! $code is not registered in the devices table (broker login still works)."; fi
fi

cat <<EOF

Device credential for $code
  MQTT username : $code
  MQTT password : $token

Copy it into firmware/include/secrets.h now; it is not stored anywhere in plain text.
EOF
