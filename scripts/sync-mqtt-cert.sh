#!/usr/bin/env bash
# Copy Caddy's Let's Encrypt certificate for $DOMAIN to mqtt/certs/ so Mosquitto
# serves the same certificate on 8883 (PRD §6.9). Restarts the broker only when
# the certificate changed. Run daily from cron (infra/vm/bootstrap.sh sets it up).
#
# Must run as root on the VM: Caddy writes its key files as root with mode 0600.
source "$(dirname "$0")/lib.sh"
load_env

[ "${TLS_MODE:-acme}" = acme ] || die "TLS_MODE=$TLS_MODE: use scripts/gen-dev-certs.sh instead."

src="volumes/caddy-data/caddy/certificates/acme-v02.api.letsencrypt.org-directory/$DOMAIN"
crt="$src/$DOMAIN.crt"
key="$src/$DOMAIN.key"

if [ ! -f "$crt" ]; then
  die "No certificate yet at $crt.
  Start the proxy (docker compose up -d proxy), make sure $DOMAIN resolves to this
  machine and ports 80/443 are open, then check: docker compose logs proxy"
fi

mkdir -p mqtt/certs
if cmp -s "$crt" mqtt/certs/server.crt && cmp -s "$key" mqtt/certs/server.key; then
  info "MQTT certificate is current ($(openssl x509 -in "$crt" -noout -enddate))."
  exit 0
fi

# Caddy's .crt holds the full chain (leaf + intermediate), which Mosquitto serves as-is.
install -m 0644 -o 1883 -g 1883 "$crt" mqtt/certs/server.crt
install -m 0600 -o 1883 -g 1883 "$key" mqtt/certs/server.key
info "Copied certificate: $(openssl x509 -in mqtt/certs/server.crt -noout -subject -enddate | tr '\n' ' ')"

# A restart (not SIGHUP) guarantees the new key is loaded. Nodes reconnect on their own.
if broker_running; then
  docker compose restart mqtt >/dev/null
  info "Broker restarted with the new certificate."
else
  docker compose up -d mqtt >/dev/null
  info "Broker started."
fi
