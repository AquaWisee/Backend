#!/usr/bin/env bash
# (Re)create mqtt/config/passwd with the backend and monitor users from .env.
# Device users are added afterwards with scripts/mqtt-add-device.sh.
#
# WARNING: this recreates the file, so existing device tokens are removed.
# Use --keep-devices to only (re)set the two service users.
source "$(dirname "$0")/lib.sh"
load_env

: "${MQTT_BACKEND_USER:?}" "${MQTT_BACKEND_PASSWORD:?}" "${MQTT_MONITOR_USER:?}" "${MQTT_MONITOR_PASSWORD:?}"
[[ "$MQTT_BACKEND_PASSWORD" == change-me || "$MQTT_MONITOR_PASSWORD" == change-me ]] \
  && die "Run scripts/init-env.sh first."

if [ "${1:-}" = "--keep-devices" ] && [ -f mqtt/config/passwd ]; then
  mosq_passwd -b /mosquitto/config/passwd "$MQTT_BACKEND_USER" "$MQTT_BACKEND_PASSWORD"
else
  mosq_passwd -c -b /mosquitto/config/passwd "$MQTT_BACKEND_USER" "$MQTT_BACKEND_PASSWORD"
fi
mosq_passwd -b /mosquitto/config/passwd "$MQTT_MONITOR_USER" "$MQTT_MONITOR_PASSWORD"

# The acl file is in git; make it readable by the broker user only.
docker run --rm -v "$HOST_ROOT/mqtt/config:/mosquitto/config" "$MOSQUITTO_IMAGE" \
  sh -c "chown mosquitto:mosquitto /mosquitto/config/acl && chmod 0600 /mosquitto/config/acl"

info "passwd now holds: $MQTT_BACKEND_USER, $MQTT_MONITOR_USER"
reload_broker
