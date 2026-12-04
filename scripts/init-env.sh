#!/usr/bin/env bash
# Replace every "change-me" in .env with a random secret. Safe to re-run: values
# that are already set are left alone.
source "$(dirname "$0")/lib.sh"

[ -f .env ] || { cp .env.example .env; info "Created .env from .env.example"; }

for key in POSTGRES_PASSWORD MQTT_BACKEND_PASSWORD MQTT_MONITOR_PASSWORD JWT_SIGNING_KEY BOOTSTRAP_ADMIN_PASSWORD; do
  if grep -q "^${key}=change-me$" .env; then
    len=24; [ "$key" = JWT_SIGNING_KEY ] && len=48     # 48 random bytes = 384-bit HMAC key
    [ "$key" = BOOTSTRAP_ADMIN_PASSWORD ] && len=9  # 18 hex chars; printed below
    value="$(openssl rand -hex "$len")"
    sed -i.bak "s|^${key}=change-me$|${key}=${value}|" .env && rm -f .env.bak
    info "Generated $key"
  fi
done

chmod 600 .env 2>/dev/null || true
grep -q "^DOMAIN=aquawise.example.com$" .env && echo "!! Set DOMAIN (and ACME_EMAIL) in .env before starting the stack."
echo "First admin login: $(grep ^BOOTSTRAP_ADMIN_EMAIL= .env | cut -d= -f2) / $(grep ^BOOTSTRAP_ADMIN_PASSWORD= .env | cut -d= -f2)"
exit 0
