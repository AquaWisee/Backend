#!/usr/bin/env bash
# AQUAWISE cloud VM bootstrap (PRD §6.9 option A).
# Target: fresh Ubuntu 24.04 LTS, 2 vCPU / 4 GB RAM. Run once, as root:
#
#   sudo bash infra/vm/bootstrap.sh
#
# Installs Docker Engine + Compose plugin, turns on the host firewall, adds swap,
# enables unattended security upgrades and installs the cron jobs for nightly
# backups and the MQTT certificate sync. Idempotent: safe to re-run.
set -euo pipefail

APP_DIR="${APP_DIR:-/opt/aquawise}"
DEPLOY_USER="${SUDO_USER:-${DEPLOY_USER:-}}"

[ "$(id -u)" -eq 0 ] || { echo "Run as root: sudo bash $0"; exit 1; }
. /etc/os-release
[ "$ID" = ubuntu ] || echo "!! Tested on Ubuntu 24.04; this is $PRETTY_NAME."

echo "==> Base packages"
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
apt-get upgrade -yq
apt-get install -yq ca-certificates curl git ufw unattended-upgrades openssl rclone

echo "==> Docker Engine (official apt repository)"
if ! command -v docker >/dev/null; then
  install -m 0755 -d /etc/apt/keyrings
  curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
  chmod a+r /etc/apt/keyrings/docker.asc
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu ${UBUNTU_CODENAME:-$VERSION_CODENAME} stable" \
    > /etc/apt/sources.list.d/docker.list
  apt-get update -q
  apt-get install -yq docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
fi
systemctl enable --now docker
if [ -n "$DEPLOY_USER" ] && [ "$DEPLOY_USER" != root ]; then
  usermod -aG docker "$DEPLOY_USER"
  echo "    $DEPLOY_USER added to the docker group (log out and back in)."
fi

echo "==> Host firewall (ufw)"
# The cloud provider's firewall / NSG must allow the same ports (docs/vm-setup.md).
ufw default deny incoming
ufw default allow outgoing
ufw allow OpenSSH
ufw allow 80/tcp     comment 'HTTP -> HTTPS redirect, ACME challenge'
ufw allow 443/tcp    comment 'HTTPS: web dashboard, API, SignalR'
ufw allow 443/udp    comment 'HTTP/3'
ufw allow 8883/tcp   comment 'MQTT over TLS (ESP32 nodes)'
ufw --force enable
# Note: Docker-published ports bypass ufw's INPUT chain. Only 80/443/8883 are
# published in docker-compose.yml, so PostgreSQL and MQTT 1883 stay internal.

echo "==> Swap (2 GB) for image builds on a 4 GB VM"
if ! swapon --show | grep -q /swapfile; then
  fallocate -l 2G /swapfile
  chmod 600 /swapfile
  mkswap /swapfile >/dev/null
  swapon /swapfile
  grep -q '^/swapfile' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi

echo "==> Automatic security updates"
dpkg-reconfigure -f noninteractive unattended-upgrades

echo "==> App directory $APP_DIR"
mkdir -p "$APP_DIR" /opt/aquawise-backups
if [ -n "$DEPLOY_USER" ] && [ "$DEPLOY_USER" != root ]; then
  chown "$DEPLOY_USER":"$DEPLOY_USER" "$APP_DIR"
fi

echo "==> Cron jobs (/etc/cron.d/aquawise)"
# The VM clock stays on UTC (PostgreSQL stores UTC). 18:00 UTC = 02:00 Asia/Manila.
cat > /etc/cron.d/aquawise <<EOF
SHELL=/bin/bash
PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
# Nightly database backup, 02:00 Manila
0 18 * * * root cd $APP_DIR && scripts/backup-db.sh >> /var/log/aquawise-backup.log 2>&1
# Hand Caddy's renewed Let's Encrypt certificate to Mosquitto, 03:15 Manila
15 19 * * * root cd $APP_DIR && scripts/sync-mqtt-cert.sh >> /var/log/aquawise-cert.log 2>&1
EOF
chmod 644 /etc/cron.d/aquawise

echo
echo "Bootstrap done. Docker: $(docker --version | cut -d, -f1), $(docker compose version)"
echo "Next: follow docs/vm-setup.md from step 3 (clone the repo into $APP_DIR)."
