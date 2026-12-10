#!/usr/bin/env bash
set -euo pipefail

# Query Gate single-command installer (Dokploy-style)
# Usage:
#   curl -sSL https://raw.githubusercontent.com/arjunreddy-001/query-gate/main/scripts/install.sh | sudo bash
#   curl -sSL https://raw.githubusercontent.com/arjunreddy-001/query-gate/main/scripts/install.sh | sudo bash -s -- --domain querygate.example.com

REPO_RAW_BASE="${QUERYGATE_RAW_BASE:-https://raw.githubusercontent.com/arjunreddy-001/query-gate/main}"
INSTALL_DIR="${QUERYGATE_DIR:-/opt/query-gate}"
PROJECT_NAME="${COMPOSE_PROJECT_NAME:-querygate}"
IMAGE_REPO="${QUERYGATE_IMAGE:-ghcr.io/arjunreddy-001/query-gate}"
UPDATER_IMAGE_REPO="${QUERYGATE_UPDATER_IMAGE:-ghcr.io/arjunreddy-001/query-gate-updater}"
VERSION="latest"
DOMAIN=""
PORT="5176"
ENABLE_PROXY="auto"
ACTION="install"
NON_INTERACTIVE="false"

usage() {
  cat <<'EOF'
Query Gate Installer

Options:
  --domain <host>     Domain name for automatic Caddy HTTPS reverse proxy (ports 80/443)
  --port <port>       Host HTTP port when no reverse proxy is enabled (default: 5176)
  --version <tag>     Image tag to install (default: latest, or e.g. 0.1.0)
  --dir <path>        Installation directory (default: /opt/query-gate)
  --no-proxy          Skip Caddy HTTPS setup and expose HTTP port only
  --upgrade           Pull the requested version and recreate containers
  --uninstall         Stop Query Gate containers (preserves volumes unless --purge is added)
  --purge             Remove volumes as well when used with --uninstall
  --yes               Run non-interactively using flags/defaults
  -h, --help          Show this help message
EOF
}

PURGE="false"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --domain)
      DOMAIN="${2:-}"
      ENABLE_PROXY="true"
      shift 2
      ;;
    --port)
      PORT="${2:-5176}"
      shift 2
      ;;
    --version)
      VERSION="${2:-latest}"
      shift 2
      ;;
    --dir)
      INSTALL_DIR="${2:-/opt/query-gate}"
      shift 2
      ;;
    --no-proxy)
      ENABLE_PROXY="false"
      shift
      ;;
    --upgrade)
      ACTION="upgrade"
      shift
      ;;
    --uninstall)
      ACTION="uninstall"
      shift
      ;;
    --purge)
      PURGE="true"
      shift
      ;;
    --yes)
      NON_INTERACTIVE="true"
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage
      exit 1
      ;;
  esac
done

log() { printf '[query-gate] %s\n' "$*"; }
err() { printf '[query-gate] ERROR: %s\n' "$*" >&2; }

require_root() {
  if [[ "${EUID:-$(id -u)}" -ne 0 ]]; then
    err "Please run as root or with sudo."
    exit 1
  fi
}

check_os_arch() {
  local os arch
  os="$(uname -s)"
  arch="$(uname -m)"
  if [[ "$os" != "Linux" ]]; then
    err "Single-command installer supports Linux servers. Detected: $os."
    exit 1
  fi
  case "$arch" in
    x86_64|amd64|aarch64|arm64) ;;
    *)
      err "Unsupported CPU architecture: $arch (supported: x86_64, aarch64)."
      exit 1
      ;;
  esac
}

ensure_docker() {
  if ! command -v docker >/dev/null 2>&1; then
    log "Docker not found. Installing Docker Engine..."
    curl -fsSL https://get.docker.com | sh
  fi

  if command -v systemctl >/dev/null 2>&1; then
    systemctl enable --now docker >/dev/null 2>&1 || true
  fi

  if ! docker compose version >/dev/null 2>&1; then
    err "Docker Compose v2 plugin is required ('docker compose'). Please install docker-compose-plugin."
    exit 1
  fi
}

rand_hex() {
  openssl rand -hex "$1"
}

rand_base64() {
  openssl rand -base64 "$1" | tr -d '\n'
}

prompt_domain_if_tty() {
  if [[ "$ENABLE_PROXY" == "auto" && "$NON_INTERACTIVE" != "true" && -t 0 ]]; then
    echo ""
    printf 'Optional: Enter a domain name for automatic HTTPS via Caddy (leave blank for port %s): ' "$PORT"
    read -r input_domain || true
    input_domain="${input_domain// /}"
    if [[ -n "$input_domain" ]]; then
      DOMAIN="$input_domain"
      ENABLE_PROXY="true"
    else
      ENABLE_PROXY="false"
    fi
  elif [[ "$ENABLE_PROXY" == "auto" ]]; then
    ENABLE_PROXY="false"
  fi
}

download_file() {
  local url="$1" dest="$2"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL "$url" -o "$dest"
  elif command -v wget >/dev/null 2>&1; then
    wget -qO "$dest" "$url"
  else
    err "Neither curl nor wget is installed."
    exit 1
  fi
}

do_uninstall() {
  if [[ ! -f "$INSTALL_DIR/compose.yaml" ]]; then
    log "No installation found at $INSTALL_DIR."
    exit 0
  fi
  log "Stopping Query Gate stack in $INSTALL_DIR..."
  if [[ "$PURGE" == "true" ]]; then
    docker compose -f "$INSTALL_DIR/compose.yaml" --env-file "$INSTALL_DIR/.env" -p "$PROJECT_NAME" down -v
  else
    docker compose -f "$INSTALL_DIR/compose.yaml" --env-file "$INSTALL_DIR/.env" -p "$PROJECT_NAME" down
  fi
  log "Uninstall complete."
  exit 0
}

do_upgrade() {
  if [[ ! -f "$INSTALL_DIR/compose.yaml" || ! -f "$INSTALL_DIR/.env" ]]; then
    err "No existing installation found at $INSTALL_DIR."
    exit 1
  fi
  log "Updating compose definition..."
  download_file "$REPO_RAW_BASE/deploy/compose.prod.yaml" "$INSTALL_DIR/compose.yaml"
  if [[ -n "$VERSION" && "$VERSION" != "keep" ]]; then
    sed -i.bak "s|^QUERYGATE_VERSION=.*|QUERYGATE_VERSION=$VERSION|" "$INSTALL_DIR/.env" && rm -f "$INSTALL_DIR/.env.bak"
  fi
  log "Pulling updated images..."
  docker compose -f "$INSTALL_DIR/compose.yaml" --env-file "$INSTALL_DIR/.env" -p "$PROJECT_NAME" pull
  log "Restarting services..."
  docker compose -f "$INSTALL_DIR/compose.yaml" --env-file "$INSTALL_DIR/.env" -p "$PROJECT_NAME" up -d
  log "Upgrade complete."
  exit 0
}

wait_for_health() {
  local port="$1"
  local attempts=45
  log "Waiting for Query Gate health check on port $port..."
  for _ in $(seq 1 "$attempts"); do
    if curl -fsS "http://127.0.0.1:${port}/health" >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
  done
  err "Query Gate did not become healthy within 90s. Check logs: docker compose -f $INSTALL_DIR/compose.yaml -p $PROJECT_NAME logs -f query-gate"
  return 1
}

main() {
  require_root
  check_os_arch

  if [[ "$ACTION" == "uninstall" ]]; then
    do_uninstall
  fi

  ensure_docker

  if [[ "$ACTION" == "upgrade" ]]; then
    do_upgrade
  fi

  prompt_domain_if_tty

  mkdir -p "$INSTALL_DIR"
  chmod 750 "$INSTALL_DIR"

  log "Downloading production Compose configuration..."
  download_file "$REPO_RAW_BASE/deploy/compose.prod.yaml" "$INSTALL_DIR/compose.yaml"

  if [[ ! -f "$INSTALL_DIR/.env" ]]; then
    log "Generating secure credentials in $INSTALL_DIR/.env..."
    local db_pass enc_key jwt_key upd_token profiles=""
    db_pass="$(rand_hex 20)"
    enc_key="$(rand_base64 32)"
    jwt_key="$(rand_base64 64)"
    upd_token="$(rand_hex 32)"
    if [[ "$ENABLE_PROXY" == "true" && -n "$DOMAIN" ]]; then
      profiles="proxy"
    fi

    cat >"$INSTALL_DIR/.env" <<EOF
COMPOSE_PROJECT_NAME=${PROJECT_NAME}
QUERYGATE_DIR=${INSTALL_DIR}
QUERYGATE_IMAGE=${IMAGE_REPO}
QUERYGATE_VERSION=${VERSION#v}
QUERYGATE_UPDATER_IMAGE=${UPDATER_IMAGE_REPO}
QUERYGATE_UPDATER_VERSION=latest
PORT=${PORT}
DB_PASSWORD=${db_pass}
ENCRYPTION_KEY=${enc_key}
JWT_KEY=${jwt_key}
UPDATER_TOKEN=${upd_token}
APPLY_MIGRATIONS=true
LANDING_DEFAULT_PAGE=home
QUERYGATE_DOMAIN=${DOMAIN}
COMPOSE_PROFILES=${profiles}
EOF
    chmod 600 "$INSTALL_DIR/.env"
  else
    log "Existing $INSTALL_DIR/.env found; keeping current secrets."
  fi

  if [[ "$ENABLE_PROXY" == "true" && -n "$DOMAIN" ]]; then
    download_file "$REPO_RAW_BASE/deploy/Caddyfile.template" "$INSTALL_DIR/Caddyfile"
  fi

  log "Pulling Query Gate container images..."
  docker compose -f "$INSTALL_DIR/compose.yaml" --env-file "$INSTALL_DIR/.env" -p "$PROJECT_NAME" pull

  log "Starting Query Gate stack..."
  docker compose -f "$INSTALL_DIR/compose.yaml" --env-file "$INSTALL_DIR/.env" -p "$PROJECT_NAME" up -d

  wait_for_health "$PORT"

  echo ""
  log "Query Gate is installed and running!"
  if [[ "$ENABLE_PROXY" == "true" && -n "$DOMAIN" ]]; then
    log "Open https://${DOMAIN}/Account/Setup to create your root SuperAdmin account."
  else
    local host_ip
    host_ip="$(hostname -I 2>/dev/null | awk '{print $1}' || echo "localhost")"
    log "Open http://${host_ip}:${PORT}/Account/Setup to create your root SuperAdmin account."
    log "Note: For remote deployments, place Query Gate behind HTTPS or re-run with --domain <your-domain>."
  fi
  log "Manage stack: docker compose -f ${INSTALL_DIR}/compose.yaml --env-file ${INSTALL_DIR}/.env -p ${PROJECT_NAME} ps"
}

main "$@"
