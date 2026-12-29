
# ---- Safe replacement: shared by every container recipe ------------------------------------------------------------
# The recipe part above sets the settings and defines prepare_image (sets IMAGE, and IMAGE_REPO/IMAGE_TAG when it builds one)
# and start_container NAME PUBLISH.
#
# The new version is first started next to the old one on a temporary port, health-checked there and watched for a moment; the
# old one is not touched until that passes. Only then is the old one stopped (its port is needed) and renamed to <name>-previous, which is
# kept until the new one has been confirmed healthy on the real port and watched there too. While the swap is in progress a trap puts the previous
# one back if the script is stopped or fails, and the next run puts it back (or finishes the swap) if the script was killed
# outright, so a version that cannot run never replaces one that can.

# One container per project and environment on a host: the process is shared by every environment, so the ids are read at deploy time.
require_number "The project id" "$PROJECT_ID"
require_number "The environment id" "$ENVIRONMENT_ID"
require_port "The port the app listens on" "$CONTAINER_PORT"

# "auto" leaves the choice of the host port to this script; see choose_host_port.
HOST_PORT_IS_FREE_CHOICE=0
if [ "$HOST_PORT" != "auto" ]; then require_port "The host port" "$HOST_PORT"; fi

CONTAINER_NAME="${CONTAINER_NAME_BASE}-p${PROJECT_ID}-e${ENVIRONMENT_ID}"
CANDIDATE_NAME="${CONTAINER_NAME}-candidate"
PREVIOUS_NAME="${CONTAINER_NAME}-previous"
PREVIOUS_IMAGE_TAG=""
SWAP_ACTIVE=0
WORK_PID=""
START_ERROR=""
HAS_ANSWERED=0
FAILURE_CODE=unknown
FAILURE_DETAIL=""
FAILURE_ONLY=0

# A Docker tag is at most 128 characters of [A-Za-z0-9_.-] and cannot start with '.' or '-'.
docker_tag() {
  local tag
  tag="$(printf '%s' "$1" | tr -c 'A-Za-z0-9_.-' '-' | cut -c1-128)"

  case "$tag" in
    [A-Za-z0-9_]*) ;;
    *) tag="$(printf 'v%s' "$tag" | cut -c1-128)" ;;
  esac

  printf '%s' "$tag"
}

require_docker() {
  command -v docker >/dev/null 2>&1 || fail_because no_docker "" "Docker is required on this target but 'docker' was not found on the PATH. Install Docker on the target, then deploy again."
  docker info >/dev/null 2>&1 || fail_because docker_unreachable "" "Docker is installed on this target but the Docker daemon cannot be reached by this user. Start it, or give this user access to it, then deploy again."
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
  shown docker logs --tail 40 "$1" || true
}

# The host port a container is published on, whatever it was started with.
published_port() { docker port "$1" "${CONTAINER_PORT}/tcp" 2>/dev/null | head -n 1 | sed 's/.*://' || true; }

# wait_healthy NAME [SECONDS]
wait_healthy() {
  local name="$1" port deadline=$((SECONDS + ${2:-$HEALTH_TIMEOUT_SECONDS}))

  while [ "$SECONDS" -lt "$deadline" ]; do
    # Read every time: a temporary port is another one after each restart of the container.
    port="$(published_port "$name")"

    if [ -n "$port" ] && http_ok "http://127.0.0.1:${port}${HEALTH_PATH}"; then return 0; fi
    if ! container_running "$name"; then return 1; fi
    sleep 1
  done

  return 1
}

restart_count() { docker inspect --format '{{.RestartCount}}' "$1" 2>/dev/null || true; }

# An app can answer and crash a moment later, when it first needs its database for example, and Docker starts it again and again. So a container that has answered must
# then run for WATCH_SECONDS without a restart, and still answer. One restart is allowed and starts the time anew: some apps restart themselves once after setting up.
stays_healthy() {
  local name="$1" quiet_until=$((SECONDS + WATCH_SECONDS)) restarts now restarted=0

  HAS_ANSWERED=1
  restarts="$(restart_count "$name")"

  while [ "$SECONDS" -lt "$quiet_until" ]; do
    sleep 1
    now="$(restart_count "$name")"

    # Nothing: Docker was too busy to say. That is no restart, so it is asked again; whether the app runs is checked at the end in any case.
    if [ -z "$now" ]; then continue; fi
    if [ -z "$restarts" ]; then restarts="$now"; fi
    if [ "$now" = "$restarts" ]; then continue; fi
    if [ "$restarted" = "1" ] || ! wait_healthy "$name"; then return 1; fi

    restarted=1
    restarts="$now"
    quiet_until=$((SECONDS + WATCH_SECONDS))
  done

  wait_healthy "$name" 10
}

# The status the app answers the health path with, or 000 when nothing answers.
http_status() {
  if command -v curl >/dev/null 2>&1; then
    curl -g -s -o /dev/null -w '%{http_code}' --max-time 3 "$1" 2>/dev/null || true
  else
    wget -S -O /dev/null -T 3 "$1" 2>&1 | sed -n 's/.*HTTP\/[0-9.]* \([0-9][0-9]*\).*/\1/p' | tail -n 1 || true
  fi
}

# The TCP sockets listening inside a container, one "HEX-ADDRESS PORT" a line: read in the container, or from its process on the host when its image has no cat.
listening_sockets() {
  local tables pid address state

  tables="$(docker exec "$1" cat /proc/net/tcp /proc/net/tcp6 2>/dev/null || true)"

  if [ -z "$tables" ]; then
    pid="$(docker inspect --format '{{.State.Pid}}' "$1" 2>/dev/null || true)"
    tables="$(cat "/proc/$pid/net/tcp" "/proc/$pid/net/tcp6" 2>/dev/null || true)"
  fi

  printf '%s\n' "$tables" | while read -r _ address _ state _; do
    if [ "$state" = "0A" ]; then printf '%s %d\n' "${address%:*}" "0x${address##*:}"; fi
  done
}

# Whether a container was ever stopped for using too much memory: ID STATE. The state can forget it as soon as Docker starts the container again; Docker's events do not.
# Docker loses an oom event now and then, but not the container's end. An end with 137 and no kill event before it was not asked for through Docker, and is nearly always memory:
# otherwise somebody killed the process on the server itself, or the app ended with that very code.
# They only make the reason better: when they do not come within 5 seconds, or cannot be read, what the state says stands.
# A docker that hangs must not keep the script's own output open either, or whoever runs the script would go on waiting for it.
ran_out_of_memory() {
  local event code killed=0

  if [ "$2" = "true" ]; then return 0; fi
  if [ -z "$1" ]; then return 1; fi

  while read -r -t 5 event code; do
    case "$event $code" in
      oom*) return 0 ;;
      kill*) killed=1 ;;
      "die 137") if [ "$killed" = "0" ]; then return 0; fi ;;
    esac
  done < <(exec 2>/dev/null; exec docker events --since 1h --until "$(($(date +%s) + 1))" --filter "container=$1" --filter event=oom --filter event=kill --filter event=die --format '{{.Action}} {{ index .Actor.Attributes "exitCode" }}')

  return 1
}

# Sets FAILURE_CODE, FAILURE_DETAIL and FAILURE_ONLY to why a container that was started is not healthy. NAME PORT, the port being the one it is published on.
explain_unhealthy() {
  local state running restarting restarts exit_code out_of_memory id status address port loopback=0 other="" several=0 inside=""

  state="$(docker inspect --format '{{.State.Running}} {{.State.Restarting}} {{.RestartCount}} {{.State.ExitCode}} {{.State.OOMKilled}} {{.Id}}' "$1" 2>/dev/null || true)"
  read -r running restarting restarts exit_code out_of_memory id <<< "$state" || true

  if [ "$running" != "true" ] || [ "$restarting" = "true" ] || [ "${restarts:-0}" != "0" ]; then
    if ran_out_of_memory "$id" "$out_of_memory"; then
      FAILURE_CODE=out_of_memory
    elif [ "$HAS_ANSWERED" = "1" ]; then
      FAILURE_CODE=restart_loop
      # Docker forgets the exit code as soon as the container runs again.
      if [ "$running" != "true" ] || [ "$restarting" = "true" ]; then FAILURE_DETAIL="$exit_code"; fi
    else
      FAILURE_CODE=exited_at_start
      FAILURE_DETAIL="$exit_code"
    fi

    return 0
  fi

  status="$(http_status "http://127.0.0.1:${2}${HEALTH_PATH}")"

  if [ -n "$status" ] && [ "$status" != "000" ]; then
    FAILURE_CODE=error_status
    FAILURE_DETAIL="$status"
    return 0
  fi

  FAILURE_CODE=no_answer

  while read -r address port; do
    if [ -z "$port" ]; then continue; fi

    case "$address" in
      # Docker's own name server, 127.0.0.11, is no part of the app.
      0B00007F) ;;
      *7F|00000000000000000000000001000000)
        inside="$inside $port"
        if [ "$port" = "$CONTAINER_PORT" ]; then loopback=1; fi
        ;;
      *)
        if [ "$port" = "$CONTAINER_PORT" ]; then return 0; fi
        if [ -n "$other" ] && [ "$port" != "$other" ]; then several=1; fi
        if [ -z "$other" ] || [ "$port" -lt "$other" ]; then other="$port"; fi
        ;;
    esac
  done <<< "$(listening_sockets "$1")"

  if [ "$loopback" = "1" ]; then
    FAILURE_CODE=localhost_only
  elif [ -n "$other" ]; then
    FAILURE_CODE=port_mismatch
    FAILURE_DETAIL="$other"
    for port in $inside; do if [ "$port" != "$other" ]; then several=1; fi; done
    if [ "$several" = "0" ]; then FAILURE_ONLY=1; fi
  fi
}

# With only="1" the port that is named is the only one anything in the container listens on. Of several, one on localhost included, which one is the app is not known. asked is the port it was expected on, wherever that came from.
fail_unhealthy() {
  if [ "$FAILURE_ONLY" = "1" ]; then fail_because "$FAILURE_CODE" "$FAILURE_DETAIL" "$1" only 1 asked "$CONTAINER_PORT"; fi

  fail_because "$FAILURE_CODE" "$FAILURE_DETAIL" "$1"
}

# start_container, keeping what it wrote to stderr in START_ERROR so a failure can be explained. In a subshell: a script that is stopped here goes back with its output where this one's is,
# and what it says of that belongs in the log. Its own trap makes a stop that reaches the script and this subshell, but not docker, wait until docker has ended: a container that comes later could
# take the name the previous one is getting back.
start_new() {
  local status=0 errors
  errors="$(mktemp)"
  (trap 'exit 143' TERM; start_container "$1" "$2") 2>"$errors" >/dev/null || status=$?
  START_ERROR="$(cat "$errors")"
  rm -f "$errors"

  if [ -n "$START_ERROR" ]; then shown printf '%s\n' "$START_ERROR"; fi

  return "$status"
}

port_was_taken() {
  case "$START_ERROR" in
    *"port is already allocated"*|*"address already in use"*|*"ports are not available"*) return 0 ;;
    *) return 1 ;;
  esac
}

# The address other machines on this one's network reach it at, as far as it can tell; empty when it cannot. Nothing is sent: the route is only looked up.
machine_address() {
  local address=""

  if command -v ip >/dev/null 2>&1; then address="$(ip -4 route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([0-9.]*\).*/\1/p' | head -n 1 || true)"; fi
  if [ -z "$address" ] && command -v hostname >/dev/null 2>&1; then address="$(hostname -I 2>/dev/null | cut -d' ' -f1 || true)"; fi

  printf '%s' "$address"
}

port_answers() { (exec 3<>"/dev/tcp/127.0.0.1/$1") >/dev/null 2>&1; }

next_free_port() {
  HOST_PORT="$1"

  while port_answers "$HOST_PORT"; do HOST_PORT=$((HOST_PORT + 1)); done
}

# The app keeps the port it already has, so its address does not change with a new version. Its first port is looked for from a place that depends only on the
# project and environment, so it gets the same one again if its container was removed.
choose_host_port() {
  if [ "$HOST_PORT" != "auto" ]; then return 0; fi

  HOST_PORT="$(docker inspect --format '{{range .HostConfig.PortBindings}}{{range .}}{{.HostPort}} {{ end }}{{ end }}' "$CONTAINER_NAME" 2>/dev/null | cut -d' ' -f1 || true)"

  if [ -z "$HOST_PORT" ]; then
    HOST_PORT_IS_FREE_CHOICE=1
    next_free_port $((20000 + (PROJECT_ID * 31 + ENVIRONMENT_ID) % 9000))
  fi

  log "The app is published on port $HOST_PORT."
}

# Starts the new version on its real port. A port nobody answered on can still be held (by a service on another address), so a first port that turns out taken is
# given up for the next one.
start_on_host_port() {
  local tries=0

  while ! start_new "$CONTAINER_NAME" "${HOST_PORT}:${CONTAINER_PORT}"; do
    if [ "$HOST_PORT_IS_FREE_CHOICE" != "1" ] || ! port_was_taken || [ "$tries" -ge 20 ]; then return 1; fi

    tries=$((tries + 1))
    remove_container "$CONTAINER_NAME"
    next_free_port $((HOST_PORT + 1))
    log "That port is taken; trying port $HOST_PORT."
  done
}

live_is_healthy() {
  container_running "$CONTAINER_NAME" && wait_healthy "$CONTAINER_NAME" 20
}

# Only what goes wrong is worth showing; on success docker prints the name.
start_again() {
  docker start "$CONTAINER_NAME" >/dev/null
}

# Puts the previous container back under the live name and starts it. Safe to call when nothing is in progress.
restore_previous() {
  if container_exists "$PREVIOUS_NAME"; then
    remove_container "$CONTAINER_NAME"
    docker rename "$PREVIOUS_NAME" "$CONTAINER_NAME" || true
  fi

  if container_exists "$CONTAINER_NAME" && ! container_running "$CONTAINER_NAME"; then
    shown start_again || log "ERROR: the previous version could not be started again. Its container is '$CONTAINER_NAME'; start it by hand."
  fi
}

rollback_swap() {
  if [ "$SWAP_ACTIVE" != "1" ]; then return 0; fi

  SWAP_ACTIVE=0
  log "The swap did not finish; restoring the previous version."
  restore_previous
}

# with_children PID: it and everything it started, the youngest first. The docker command can be a wrapper around the real one, which would go on without it.
with_children() {
  local child

  for child in $({ ps -A -o pid= -o ppid= 2>/dev/null || ps -o pid,ppid 2>/dev/null; } | awk -v parent="$1" '$2 == parent { print $1 }' || true); do with_children "$child"; done

  printf '%s\n' "$1"
}

# ended_within SECONDS PID...: whether all of them ended in that time.
ended_within() {
  local until=$((SECONDS + $1))
  shift

  while kill -0 "$@" 2>/dev/null; do
    if [ "$SECONDS" -ge "$until" ]; then return 1; fi
    sleep 0.5
  done
}

# A command the recipe part started in the background and names in WORK_PID must not go on when this script ends.
stop_work() {
  local pids

  if [ -z "$WORK_PID" ]; then return 0; fi

  pids="$(with_children "$WORK_PID")"
  WORK_PID=""

  # Not quoted: one id a word.
  kill $pids 2>/dev/null || true
  ended_within 10 $pids || kill -9 $pids 2>/dev/null || true
}

on_exit() {
  local code=$?

  trap - EXIT
  stop_work
  # Going back is finished whether or not anybody still reads the output: after a lost connection, writing to it would end the script. It is not itself in a pipe, or it would go on
  # beside the next deployment when this script is killed.
  exec > >({ cat || cat >/dev/null; } 2>/dev/null) 2>&1
  rollback_swap
  # What it said is out before the script ends; a bash that cannot wait for that just goes on.
  exec >/dev/null 2>&1
  wait "${!:-}" || true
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
    shown start_again || true
  fi
}

verify_candidate() {
  local started=0

  HAS_ANSWERED=0
  remove_container "$CANDIDATE_NAME"
  log "Starting the new version on a temporary port to check it before it replaces anything."

  if start_new "$CANDIDATE_NAME" "127.0.0.1::${CONTAINER_PORT}"; then
    started=1
  fi

  if [ "$started" = "1" ] && wait_healthy "$CANDIDATE_NAME" && stays_healthy "$CANDIDATE_NAME"; then
    remove_container "$CANDIDATE_NAME"
    return 0
  fi

  # A container that exited at once has no port any more, but is there to say so.
  if [ "$started" = "1" ]; then explain_unhealthy "$CANDIDATE_NAME" "$(published_port "$CANDIDATE_NAME")"; fi

  show_logs "$CANDIDATE_NAME"
  remove_container "$CANDIDATE_NAME"

  if [ "$HAS_ANSWERED" = "1" ]; then
    fail_unhealthy "The new version answered 'GET ${HEALTH_PATH}' and then did not keep running. The version that was running (if any) was left untouched."
  fi

  fail_unhealthy "The new version did not start, or did not answer 'GET ${HEALTH_PATH}' with a success status within ${HEALTH_TIMEOUT_SECONDS} seconds. The version that was running (if any) was left untouched."
}

record_previous_image_tag() {
  local image
  image="$(docker inspect --format '{{.Config.Image}}' "$CONTAINER_NAME" 2>/dev/null || true)"

  case "$image" in
    "${IMAGE_REPO}:"*) if [ -n "$IMAGE_REPO" ]; then PREVIOUS_IMAGE_TAG="${image#"${IMAGE_REPO}":}"; fi ;;
  esac
}

# When Squid writes the Dockerfile, Docker's older builder leaves the image the project was built in without a name, which makes the next build fast. The newest stays; older ones go, only this app's, and
# none that a container uses. Docker does not always remove the images below one with it; they are then without a name themselves, so it is asked again until nothing changes.
remove_older_leftovers() {
  local id older before=""

  while older="$(docker images -q --filter dangling=true --filter "label=squid.app=$CONTAINER_NAME" 2>/dev/null | tail -n +2 || true)" && [ "$older" != "$before" ]; do
    for id in $older; do docker rmi "$id" >/dev/null 2>&1 || true; done

    before="$older"
  done
}

# Docker sends a file of the build folder again only when its size or time changed. The files of an archive can carry the same fixed time in every version, so a
# change that keeps a file's size would be missed and the old content built again. The layer cache compares contents, so it still works.
renew_file_times() {
  shown find "$BUILD_DIR" -type f -exec touch {} + || log "The files' times could not be updated."
}

# After a successful swap: the images of this app except the running one and the one it replaced (kept for a quick rollback).
cleanup_images() {
  if [ -z "$IMAGE_REPO" ]; then return 0; fi

  local tag
  for tag in $(docker images "$IMAGE_REPO" --format '{{.Tag}}' 2>/dev/null || true); do
    if [ "$tag" = "$IMAGE_TAG" ] || [ "$tag" = "$PREVIOUS_IMAGE_TAG" ]; then continue; fi

    docker rmi "${IMAGE_REPO}:${tag}" >/dev/null 2>&1 || true
  done

  remove_older_leftovers
}

swap_in() {
  if container_exists "$CONTAINER_NAME"; then
    record_previous_image_tag
    SWAP_ACTIVE=1
    docker stop "$CONTAINER_NAME" >/dev/null || fail "The running version could not be stopped; nothing was changed."
    docker rename "$CONTAINER_NAME" "$PREVIOUS_NAME"
  fi

  local started=0

  HAS_ANSWERED=0

  if start_on_host_port; then started=1; fi

  if [ "$started" = "1" ] && wait_healthy "$CONTAINER_NAME" && stays_healthy "$CONTAINER_NAME"; then
    SWAP_ACTIVE=0
    remove_container "$PREVIOUS_NAME"
    cleanup_images
    report publishResult port "$HOST_PORT" host "$(machine_address)"{{AlsoReported}}
    log "Deployed ${APP_NAME}: container '$CONTAINER_NAME' answers on port ${HOST_PORT}."
    return 0
  fi

  if [ "$started" = "1" ]; then
    explain_unhealthy "$CONTAINER_NAME" "$HOST_PORT"
  elif port_was_taken; then
    FAILURE_CODE=port_taken
    FAILURE_DETAIL="$HOST_PORT"
  fi

  show_logs "$CONTAINER_NAME"
  remove_container "$CONTAINER_NAME"
  fail_unhealthy "The new version could not take over port ${HOST_PORT}. Any previous version is being restored."
}

