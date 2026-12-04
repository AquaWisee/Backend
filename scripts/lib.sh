# Shared helpers for scripts/*.sh. Source it; don't run it.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

# Git Bash on Windows (laptop fallback): stop MSYS from rewriting "/O=..." openssl
# subjects and container paths, and give Docker a Windows-style host path.
export MSYS_NO_PATHCONV=1
HOST_ROOT="$REPO_ROOT"
if pwd -W >/dev/null 2>&1; then HOST_ROOT="$(pwd -W)"; fi

MOSQUITTO_IMAGE="eclipse-mosquitto:2.0"

die()  { echo "ERROR: $*" >&2; exit 1; }
info() { echo "==> $*"; }

load_env() {
  [ -f .env ] || die ".env not found. Run: cp .env.example .env && scripts/init-env.sh"
  set -a
  # shellcheck disable=SC1091
  . ./.env
  set +a
}

# Device codes are uppercase letters, digits and dashes (PRD §7.1), e.g. NODE-01.
valid_device_code() { [[ "$1" =~ ^[A-Z0-9-]{3,30}$ ]]; }

# Run mosquitto_passwd in a throw-away broker container. Works whether or not the
# broker is running, and leaves the file owned by the mosquitto user (uid 1883).
mosq_passwd() {
  docker run --rm -v "$HOST_ROOT/mqtt/config:/mosquitto/config" "$MOSQUITTO_IMAGE" sh -c "
    mosquitto_passwd $* &&
    chown mosquitto:mosquitto /mosquitto/config/passwd &&
    chmod 0600 /mosquitto/config/passwd"
}

broker_running() { [ -n "$(docker compose ps -q --status running mqtt 2>/dev/null)" ]; }

reload_broker() {
  if broker_running; then
    docker compose kill -s SIGHUP mqtt >/dev/null
    info "Broker reloaded (passwd + acl)."
  fi
}
