#!/usr/bin/env bash
# Prove the broker's auth and ACL rules (NFR-10) on a running stack:
#   1. anonymous login is refused
#   2. a node can publish to its own topics
#   3. a node can NOT publish to another node's topics
#   4. the TLS listener presents a certificate the nodes will accept
#
#   scripts/mqtt-acl-test.sh NODE-01 <NODE-01 token>
#
# Client ids are forced to the username, so while this runs the real NODE-01 (if
# connected) is kicked off for a moment and reconnects by itself.
source "$(dirname "$0")/lib.sh"
load_env

code="${1:-}"; token="${2:-}"
valid_device_code "$code" && [ -n "$token" ] || die "usage: $0 NODE-01 <token>"
broker_running || die "Broker is not running: docker compose up -d mqtt"

other="ACL-TEST-OTHER"
pass=0; fail=0
ok()  { echo "  PASS  $*"; pass=$((pass+1)); }
bad() { echo "  FAIL  $*"; fail=$((fail+1)); }

mx() { docker compose exec -T mqtt "$@"; }

# Listen as the read-only monitor user for one message on $1, for up to 4 s.
# Prints the payload, or nothing on timeout.
listen() {
  mx mosquitto_sub -h localhost -p 1883 -u "$MQTT_MONITOR_USER" -P "$MQTT_MONITOR_PASSWORD" \
     -t "$1" -C 1 -W 4 2>/dev/null || true
}

echo "Broker ACL test for $code"

# 1. anonymous
if mx mosquitto_pub -h localhost -p 1883 -t aquawise/x/telemetry -m x -q 1 2>/dev/null; then
  bad "anonymous publish was accepted"
else
  ok "anonymous connection refused"
fi

# 2. own topic
listen "aquawise/$code/telemetry" > /tmp/aquawise_acl_own &
sleep 1
mx mosquitto_pub -h localhost -p 1883 -u "$code" -P "$token" -q 1 \
   -t "aquawise/$code/telemetry" -m '{"acl_test":"own"}' || true
wait
if grep -q acl_test /tmp/aquawise_acl_own; then ok "$code -> aquawise/$code/telemetry delivered"
else bad "$code could not publish to its own telemetry topic (wrong token?)"; fi

# 3. someone else's topic (the broker accepts the PUBLISH but silently drops it)
listen "aquawise/$other/telemetry" > /tmp/aquawise_acl_other &
sleep 1
mx mosquitto_pub -h localhost -p 1883 -u "$code" -P "$token" -q 1 \
   -t "aquawise/$other/telemetry" -m '{"acl_test":"spoof"}' || true
wait
if grep -q acl_test /tmp/aquawise_acl_other; then bad "$code published to aquawise/$other/telemetry"
else ok "$code -> aquawise/$other/telemetry blocked"; fi

# also: a node must not write config (backend only)
listen "aquawise/$code/config" > /tmp/aquawise_acl_cfg &
sleep 1
mx mosquitto_pub -h localhost -p 1883 -u "$code" -P "$token" -q 1 \
   -t "aquawise/$code/config" -m '{"acl_test":"cfg"}' || true
wait
if grep -q acl_test /tmp/aquawise_acl_cfg; then bad "$code wrote its own config topic"
else ok "$code -> aquawise/$code/config blocked"; fi
rm -f /tmp/aquawise_acl_own /tmp/aquawise_acl_other /tmp/aquawise_acl_cfg

# 4. TLS on 8883, verified the way the ESP32 does (chain + hostname)
if [ "${TLS_MODE:-acme}" = internal ]; then cafile=mqtt/certs/dev-ca.crt; else cafile=""; fi
if echo | openssl s_client -connect "$DOMAIN:8883" -servername "$DOMAIN" -verify_hostname "$DOMAIN" \
     -verify_return_error ${cafile:+-CAfile "$cafile"} >/tmp/aquawise_tls 2>&1; then
  ok "TLS on $DOMAIN:8883 verifies ($(grep -m1 'Protocol' /tmp/aquawise_tls | xargs))"
else
  bad "TLS on $DOMAIN:8883 failed: $(grep -m1 -E 'verify error|errno|error' /tmp/aquawise_tls)"
fi
rm -f /tmp/aquawise_tls

echo "Result: $pass passed, $fail failed"
[ "$fail" -eq 0 ]
