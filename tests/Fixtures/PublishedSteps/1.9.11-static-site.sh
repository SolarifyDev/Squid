set -euo pipefail

# ---- Prelude: shared by every recipe script ----------------------------------------------------------------------------
# A deployment replaces its variable expressions in the script as plain text, so a value that comes from the deployment (a project or environment
# name inside the extraction path, a release number) must never be written between quotes: a quote in it would end the literal.
# Every such value reaches the script as Base64 (the | ToBase64 filter), a text with no character that means anything to bash,
# and is decoded here into a variable that is only ever used quoted.

log() { printf '%s\n' "$*"; }

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }

# read_squid_var TARGET LABEL BASE64: decodes into the variable TARGET exactly, trailing newlines included.
read_squid_var() {
  case "$3" in
    ''|*[!A-Za-z0-9+/=]*) fail "The deployment did not give this script $2." ;;
  esac

  local decoded
  decoded="$({ printf '%s' "$3" | { base64 -d 2>/dev/null || base64 -D 2>/dev/null; }; printf x; } || true)"
  printf -v "$1" '%s' "${decoded%x}"
}

require_port() {
  case "$2" in
    ''|*[!0-9]*) fail "$1 '$2' is not a TCP port." ;;
  esac

  if [ "$2" -lt 1 ] || [ "$2" -gt 65535 ]; then fail "$1 '$2' is not a TCP port between 1 and 65535."; fi
}

require_number() {
  case "$2" in
    ''|*[!0-9]*) fail "$1 '$2' is not a number." ;;
  esac
}

# ---- Static site: served by a Caddy container -----------------------------------------------------------------------
APP_NAME='Acme.Web'
CONTAINER_NAME_BASE='squid-acme-web'
CONTAINER_PORT=80
HEALTH_PATH='/'
HEALTH_TIMEOUT_SECONDS=60
SITE_SUB_PATH=''
SERVER_IMAGE='caddy:2.11.9'
IMAGE_REPO=""

read_squid_var INSTALL_DIR "the folder the package was extracted into" '#{Squid.Action[Deploy package].Output.Squid.Action.Package.InstallationDirectoryPath | ToBase64}'
read_squid_var PROJECT_ID "the project id" '#{Squid.Project.Id | ToBase64}'
read_squid_var ENVIRONMENT_ID "the environment id" '#{Squid.Environment.Id | ToBase64}'
read_squid_var HOST_PORT "the host port" '#{Squid.Publish.Input.hostPort | ToBase64}'

prepare_image() {
  SITE_DIR="${INSTALL_DIR%/}"

  if [ -n "$SITE_SUB_PATH" ]; then SITE_DIR="$SITE_DIR/$SITE_SUB_PATH"; fi

  [ -f "$SITE_DIR/index.html" ] || fail "index.html was not found in the site folder; the package was not extracted where the recipe expected."

  IMAGE="$SERVER_IMAGE"
}

# The site is copied into the container (docker cp takes the path as one argument), not bind-mounted: a mount option string cannot hold every character a path can.
start_container() {
  docker create --name "$1" --restart unless-stopped --label "squid.app=$CONTAINER_NAME" -p "$2" \
    "$IMAGE" caddy file-server --root /srv --listen ":$CONTAINER_PORT" >/dev/null \
    && docker cp "$SITE_DIR/." "$1:/srv" \
    && docker start "$1"
}

# ---- Safe replacement: shared by every container recipe ------------------------------------------------------------
# The recipe part above sets the settings and defines prepare_image (sets IMAGE, and IMAGE_REPO/IMAGE_TAG when it builds one)
# and start_container NAME PUBLISH.
#
# The new version is first started next to the old one on a temporary port and health-checked there; the old one is not
# touched until that passes. Only then is the old one stopped (its port is needed) and renamed to <name>-previous, which is
# kept until the new one has been confirmed healthy on the real port. While the swap is in progress a trap puts the previous
# one back if the script is stopped or fails, and the next run puts it back (or finishes the swap) if the script was killed
# outright, so a version that cannot run never replaces one that can.

# One container per project and environment on a host: the process is shared by every environment, so the ids are read at deploy time.
require_number "The project id" "$PROJECT_ID"
require_number "The environment id" "$ENVIRONMENT_ID"
require_port "The host port" "$HOST_PORT"

CONTAINER_NAME="${CONTAINER_NAME_BASE}-p${PROJECT_ID}-e${ENVIRONMENT_ID}"
CANDIDATE_NAME="${CONTAINER_NAME}-candidate"
PREVIOUS_NAME="${CONTAINER_NAME}-previous"
PREVIOUS_IMAGE_TAG=""
SWAP_ACTIVE=0

require_docker() {
  command -v docker >/dev/null 2>&1 || fail "Docker is required on this target but 'docker' was not found on the PATH. Install Docker on the target, then deploy again."
  docker info >/dev/null 2>&1 || fail "Docker is installed on this target but the Docker daemon cannot be reached by this user. Start it, or give this user access to it, then deploy again."
}

require_http_client() {
  command -v curl >/dev/null 2>&1 || command -v wget >/dev/null 2>&1 || fail "curl or wget is required on this target to check that the app answers, and neither was found."
}

http_ok() {
  if command -v curl >/dev/null 2>&1; then
    curl -g -fsS -o /dev/null --max-time 3 "$1" >/dev/null 2>&1
  else
    wget -q -O /dev/null -T 3 "$1" >/dev/null 2>&1
  fi
}

container_exists() { docker container inspect "$1" >/dev/null 2>&1; }

container_running() { [ "$(docker ps -q --filter "name=^${1}\$" | wc -l | tr -d ' ')" != "0" ]; }

remove_container() { docker rm -f "$1" >/dev/null 2>&1 || true; }

show_logs() {
  log "Last log lines of $1:"
  docker logs --tail 40 "$1" 2>&1 || true
}

# wait_healthy NAME PORT [SECONDS]
wait_healthy() {
  local name="$1" port="$2" deadline=$((SECONDS + ${3:-$HEALTH_TIMEOUT_SECONDS}))

  while [ "$SECONDS" -lt "$deadline" ]; do
    if http_ok "http://127.0.0.1:${port}${HEALTH_PATH}"; then return 0; fi
    if ! container_running "$name"; then return 1; fi
    sleep 1
  done

  return 1
}

# The host port a container is published on, whatever it was started with.
published_port() { docker port "$1" "${CONTAINER_PORT}/tcp" 2>/dev/null | head -n 1 | sed 's/.*://' || true; }

live_is_healthy() {
  local port
  port="$(published_port "$CONTAINER_NAME")"

  [ -n "$port" ] && container_running "$CONTAINER_NAME" && wait_healthy "$CONTAINER_NAME" "$port" 20
}

# Puts the previous container back under the live name and starts it. Safe to call when nothing is in progress.
restore_previous() {
  if container_exists "$PREVIOUS_NAME"; then
    remove_container "$CONTAINER_NAME"
    docker rename "$PREVIOUS_NAME" "$CONTAINER_NAME" || true
  fi

  if container_exists "$CONTAINER_NAME" && ! container_running "$CONTAINER_NAME"; then
    docker start "$CONTAINER_NAME" >/dev/null || log "ERROR: the previous version could not be started again. Its container is '$CONTAINER_NAME'; start it by hand."
  fi
}

rollback_swap() {
  if [ "$SWAP_ACTIVE" != "1" ]; then return 0; fi

  SWAP_ACTIVE=0
  log "The swap did not finish; restoring the previous version."
  restore_previous
}

on_exit() {
  local code=$?

  trap - EXIT
  rollback_swap
  exit "$code"
}

trap on_exit EXIT
trap 'exit 143' TERM
trap 'exit 130' INT

# A run that was killed outright (nothing can trap SIGKILL) leaves one of three states; this settles it before anything else:
#  - the previous container exists and the live one is healthy: the swap had succeeded, the previous one is no longer needed;
#  - the previous container exists and the live one is missing or unhealthy: the swap had not succeeded, put the previous one back;
#  - the live container exists but is stopped (killed between stopping it and renaming it): start it.
recover_interrupted_swap() {
  if container_exists "$PREVIOUS_NAME"; then
    log "A previous deployment was interrupted while replacing the running version; settling it first."

    if container_exists "$CONTAINER_NAME" && live_is_healthy; then
      remove_container "$PREVIOUS_NAME"
    else
      restore_previous
    fi
  fi

  if container_exists "$CONTAINER_NAME" && ! container_running "$CONTAINER_NAME"; then
    log "The running version was found stopped; starting it again."
    docker start "$CONTAINER_NAME" >/dev/null || true
  fi
}

verify_candidate() {
  local port=""

  remove_container "$CANDIDATE_NAME"
  log "Starting the new version on a temporary port to check it before it replaces anything."

  if start_container "$CANDIDATE_NAME" "127.0.0.1::${CONTAINER_PORT}" >/dev/null; then
    port="$(published_port "$CANDIDATE_NAME")"
  fi

  if [ -n "$port" ] && wait_healthy "$CANDIDATE_NAME" "$port"; then
    remove_container "$CANDIDATE_NAME"
    return 0
  fi

  show_logs "$CANDIDATE_NAME"
  remove_container "$CANDIDATE_NAME"
  fail "The new version did not start, or did not answer 'GET ${HEALTH_PATH}' with a success status within ${HEALTH_TIMEOUT_SECONDS} seconds. The version that was running (if any) was left untouched."
}

record_previous_image_tag() {
  local image
  image="$(docker inspect --format '{{.Config.Image}}' "$CONTAINER_NAME" 2>/dev/null || true)"

  case "$image" in
    "${IMAGE_REPO}:"*) if [ -n "$IMAGE_REPO" ]; then PREVIOUS_IMAGE_TAG="${image#"${IMAGE_REPO}":}"; fi ;;
  esac
}

# After a successful swap: the images of this app except the running one and the one it replaced (kept for a quick rollback).
cleanup_images() {
  if [ -z "$IMAGE_REPO" ]; then return 0; fi

  local tag
  for tag in $(docker images "$IMAGE_REPO" --format '{{.Tag}}' 2>/dev/null || true); do
    if [ "$tag" = "$IMAGE_TAG" ] || [ "$tag" = "$PREVIOUS_IMAGE_TAG" ]; then continue; fi

    docker rmi "${IMAGE_REPO}:${tag}" >/dev/null 2>&1 || true
  done
}

swap_in() {
  if container_exists "$CONTAINER_NAME"; then
    record_previous_image_tag
    SWAP_ACTIVE=1
    docker stop "$CONTAINER_NAME" >/dev/null || fail "The running version could not be stopped; nothing was changed."
    docker rename "$CONTAINER_NAME" "$PREVIOUS_NAME"
  fi

  if start_container "$CONTAINER_NAME" "${HOST_PORT}:${CONTAINER_PORT}" >/dev/null && wait_healthy "$CONTAINER_NAME" "$HOST_PORT"; then
    SWAP_ACTIVE=0
    remove_container "$PREVIOUS_NAME"
    cleanup_images
    log "Deployed ${APP_NAME}: container '$CONTAINER_NAME' answers on port ${HOST_PORT}."
    return 0
  fi

  show_logs "$CONTAINER_NAME"
  remove_container "$CONTAINER_NAME"
  fail "The new version could not take over port ${HOST_PORT}. Any previous version is being restored."
}

require_docker
require_http_client
recover_interrupted_swap
prepare_image
verify_candidate
swap_in
