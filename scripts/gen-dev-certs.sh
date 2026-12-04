#!/usr/bin/env bash
# Laptop fallback (TLS_MODE=internal): create a private CA and a broker certificate
# for the laptop's LAN IP or hostname, so the ESP32 nodes can still use TLS on 8883.
#
#   scripts/gen-dev-certs.sh 192.168.8.10
#   scripts/gen-dev-certs.sh aquawise.local
#
# Outputs:
#   mqtt/certs/dev-ca.crt     CA certificate -> firmware/tools/gen_ca_header.sh mqtt/certs/dev-ca.crt
#   mqtt/certs/dev-ca.key     CA key (keep it; re-running reuses it so flashed nodes stay valid)
#   mqtt/certs/server.crt/key broker certificate, valid 825 days
source "$(dirname "$0")/lib.sh"

host="${1:-}"
[ -n "$host" ] || die "usage: $0 <laptop LAN IP or hostname>"

if [[ "$host" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  # The DNS entry is deliberate: mbedTLS on arduino-esp32 2.x only compares the
  # host string against DNS SANs, so an IP-only SAN fails verification on the node.
  san="IP:$host,DNS:$host"
else
  san="DNS:$host"
fi

out=mqtt/certs
mkdir -p "$out"
cd "$out"

if [ ! -f dev-ca.key ]; then
  openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 3650 \
    -keyout dev-ca.key -out dev-ca.crt \
    -subj "/O=AQUAWISE/CN=AQUAWISE Dev CA" \
    -addext "basicConstraints=critical,CA:TRUE" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" 2>/dev/null
  info "Created dev CA (mqtt/certs/dev-ca.crt)"
else
  info "Reusing existing dev CA"
fi

openssl req -newkey rsa:2048 -nodes -sha256 \
  -keyout server.key -out server.csr -subj "/O=AQUAWISE/CN=$host" 2>/dev/null

cat > server.ext <<EOF
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=$san
EOF

openssl x509 -req -in server.csr -CA dev-ca.crt -CAkey dev-ca.key -CAcreateserial \
  -out server.crt -days 825 -sha256 -extfile server.ext 2>/dev/null
rm -f server.csr server.ext dev-ca.srl
chmod 600 server.key dev-ca.key

openssl verify -CAfile dev-ca.crt server.crt >/dev/null
info "Broker certificate for $san:"
openssl x509 -in server.crt -noout -subject -enddate -ext subjectAltName | sed 's/^/    /'
echo
echo "Next: firmware/tools/gen_ca_header.sh mqtt/certs/dev-ca.crt   (then rebuild the firmware)"
echo "      set MQTT_HOST to \"$host\" in firmware/include/secrets.h"
