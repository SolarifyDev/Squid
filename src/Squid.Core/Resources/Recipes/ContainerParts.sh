
# ---- Safe replacement of an app of several parts -----------------------------------------------------------------------
# One part is public: its container has the app's name and is checked and swapped as the container of an app of one part. The others are internal, <name>.<part>, with no port on
# this server; the parts find each other by name on a Docker network of the app's own. One version is online or the other, never a mix:
#   1. build every image and make the network
#   2. start the internal parts that are new
#   3. check the public part beside the one that runs
#   4. replace the internal parts one by one; those that are no longer wanted are only put aside
#   5. replace the public part, and watch it and the internal ones
#   6. remove what was put aside, the public one first: that is the moment the new version counts
# Until 6 every failure goes back. What was put aside has '.previous' ('-previous' for the public part) after its name.
#
# Every container has the label squid.deployment, the same for all of one run of this script and for no other. That is how the next run tells what a run that was killed left behind:
# the containers of the version the public part is of stay, all others go.
#
# A container or network is touched only when its name and its label squid.app both say that it is this app's.
PARTS_WATCH_SECONDS=15
PART_STOP_SECONDS=30
NETWORK="$CONTAINER_NAME"
NETWORKED=0
CURRENT_PART="$PUBLIC_PART"
RUN_ID="$(printf '%s' "$DEPLOYMENT_ID" | tr -cd 'A-Za-z0-9-')-$(date +%s)-$$"
RESTARTS_BEFORE=()

# The deployment's log, kept for a script that is stopped: it goes back right where it is, and that can be while the output of a command is kept from the log.
exec 8>&1 9>&2

if [ "${#PART_NAMES[@]}" -gt 1 ]; then NETWORKED=1; fi

# fail_part CODE DETAIL PART MESSAGE: fail_because, naming the part.
fail_part() { fail_because "$1" "$2" "$4" part "${PART_NAMES[$3]}"; }

part_container() { printf '%s.%s' "$CONTAINER_NAME" "${PART_NAMES[$1]}"; }

# The places of the internal parts in the lists.
internal_parts() {
  local i

  for i in "${!PART_NAMES[@]}"; do
    if [ "$i" != "$PUBLIC_PART" ]; then printf '%s\n' "$i"; fi
  done
}

is_internal_part() {
  local i

  for i in $(internal_parts); do
    if [ "${PART_NAMES[$i]}" = "$1" ]; then return 0; fi
  done

  return 1
}

names_of_internal_parts() {
  local i names=""

  for i in $(internal_parts); do names="$names,${PART_NAMES[$i]}"; done

  printf '%s' "${names#,}"
}

# label_of CONTAINER LABEL: fails when Docker does not say.
label_of() { docker container inspect --format "{{index .Config.Labels \"$2\"}}" "$1" 2>/dev/null; }

container_status() { docker container inspect --format '{{.State.Status}}' "$1" 2>/dev/null || true; }

# The internal containers this app has on this server, one 'NAME PART STATUS RUN' a line. Fails when Docker does not say.
internal_containers() {
  local ids

  ids="$(docker ps -aq --no-trunc --filter "label=squid.app=$CONTAINER_NAME" --filter "label=squid.part")" || return 1

  if [ -z "$ids" ]; then return 0; fi

  # Not quoted: one id a word.
  docker container inspect --format '{{.Name}} {{index .Config.Labels "squid.part"}} {{.State.Status}} {{index .Config.Labels "squid.deployment"}}' $ids | while read -r name part status run; do
    name="${name#/}"

    case "$part" in
      ''|*[!a-z0-9-]*) continue ;;
    esac

    case "$name" in
      "$CONTAINER_NAME.$part"|"$CONTAINER_NAME.$part.previous") printf '%s %s %s %s\n' "$name" "$part" "$status" "$run" ;;
    esac
  done
}

# Every failed check ends here, so this is where it is said what is different for an app of several parts.
show_logs() {
  local range

  log "Last log lines of $1:"
  shown docker logs --tail 40 "$1" || true

  if [ "$NETWORKED" != "1" ]; then return 0; fi

  range="$(docker network inspect --format '{{range .IPAM.Config}}{{.Subnet}} {{ end }}' "$NETWORK" 2>/dev/null || true)"
  log "The parts of this app run on a Docker network of their own, '$NETWORK' (addresses ${range% }). If one cannot reach a database: a database on this server has to let that range in, in its own settings and in the server's firewall; a database in another container needs a port that is published on this server."
}

# start_container NAME PUBLISH, for the part CURRENT_PART. While it is only checked, the public part has no name on the network, so nothing talks to it.
start_container() {
  local part="${PART_NAMES[$CURRENT_PART]}" options word argument words=()

  options=(-d --name "$1" --restart unless-stopped --label "squid.app=$CONTAINER_NAME" --label "squid.part=$part" --label "squid.deployment=$RUN_ID")

  if [ "$CURRENT_PART" = "$PUBLIC_PART" ]; then options+=(--label "squid.parts=$(names_of_internal_parts)" -p "$2"); fi
  if [ "$NETWORKED" = "1" ]; then options+=(--network "$NETWORK"); fi
  if [ "$NETWORKED" = "1" ] && [ "$1" != "$CANDIDATE_NAME" ]; then options+=(--network-alias "$part"); fi

  for word in ${PART_COMMANDS[$CURRENT_PART]}; do
    argument=""
    if [ "$word" != "-" ]; then read_squid_var argument "the command of the part '$part'" "$word"; fi
    words+=("$argument")
  done

  {{LoadVariables}} "$part"
  {{DockerRun}} "${options[@]}" "${PART_IMAGES[$CURRENT_PART]}" ${words[@]+"${words[@]}"}
}

start_part() {
  local name started=1

  name="$(part_container "$1")"
  CURRENT_PART="$1"
  log "Starting the part '${PART_NAMES[$1]}'."
  start_new "$name" "" || started=0
  CURRENT_PART="$PUBLIC_PART"

  if [ "$started" = "1" ]; then return 0; fi

  fail_part unknown "" "$1" "The part '${PART_NAMES[$1]}' could not be started. Docker's reason is above; a command that is not in the image is the usual one."
}

# ---- The network ----

ensure_network() {
  local errors

  if [ "$NETWORKED" != "1" ]; then return 0; fi

  if docker network inspect "$NETWORK" >/dev/null 2>&1; then
    owns_network || fail "There is a Docker network named '$NETWORK' on this server that Squid did not make. Remove or rename it, then deploy again."
    return 0
  fi

  if errors="$(docker network create --label "squid.app=$CONTAINER_NAME" "$NETWORK" 2>&1 >/dev/null)"; then return 0; fi

  shown printf '%s\n' "$errors"
  fail "Docker could not make a network for the parts of this app. When it has no address range left, remove networks nobody uses ('docker network ls' lists them) or give Docker more ranges (default-address-pools), then deploy again."
}

owns_network() { [ "$(docker network inspect --format '{{index .Labels "squid.app"}}' "$NETWORK" 2>/dev/null || true)" = "$CONTAINER_NAME" ]; }

# Containers that are stopped need it too, and Docker would let it go from under them.
remove_unused_network() {
  local users

  if ! owns_network; then return 0; fi

  users="$(docker ps -aq --filter "network=$NETWORK")" || return 0

  if [ -n "$users" ]; then return 0; fi

  docker network rm "$NETWORK" >/dev/null 2>&1 || log "The network '$NETWORK' is no longer needed, but something else is connected to it, so it stays."
}

# ---- Going back, and settling what a run that was killed left ----

nothing_known() {
  log "ERROR: Docker did not say which containers this app has, so they were left as they are. Deploy again when Docker answers."
  return 1
}

# Leaves the containers of the version the public part is of, under their own names and running, and removes every other internal one.
settle_on_public() {
  local list run="" name part status its

  list="$(internal_containers)" || { nothing_known; return 1; }

  if container_exists "$CONTAINER_NAME"; then
    run="$(label_of "$CONTAINER_NAME" squid.deployment)" || { nothing_known; return 1; }
  elif ! docker info >/dev/null 2>&1; then
    nothing_known
    return 1
  fi

  while read -r name part status its; do
    if [ -n "$name" ] && { [ -z "$run" ] || [ "$its" != "$run" ]; }; then remove_container "$name"; fi
  done <<< "$list"

  while read -r name part status its; do
    if [ -z "$name" ] || [ -z "$run" ] || [ "$its" != "$run" ]; then continue; fi

    if [ "$name" != "$CONTAINER_NAME.$part" ]; then docker rename "$name" "$CONTAINER_NAME.$part" || true; fi

    start_stopped "$CONTAINER_NAME.$part"
  done <<< "$list"

  if container_exists "$CONTAINER_NAME"; then start_stopped "$CONTAINER_NAME"; fi
}

start_stopped() {
  case "$(container_status "$1")" in
    running|restarting) return 0 ;;
  esac

  shown docker_start_quietly "$1" || log "ERROR: the container '$1' could not be started again; start it by hand."
}

docker_start_quietly() { docker start "$1" >/dev/null; }

# missing_parts_of CONTAINER: the internal parts its version has and that are not there. Fails when Docker does not say.
missing_parts_of() {
  local list wanted run part

  list="$(internal_containers)" || return 1
  wanted="$(label_of "$1" squid.parts)" || return 1
  run="$(label_of "$1" squid.deployment)" || return 1

  for part in ${wanted//,/ }; do
    awk -v part="$part" -v run="$run" '$2 == part && $4 == run { found = 1 } END { exit !found }' <<< "$list" || printf '%s ' "$part"
  done
}

# The version that was put aside is online again, all of it. When some of it is gone it could not be, and the new one stays.
bring_back_previous() {
  local missing

  missing="$(missing_parts_of "$PREVIOUS_NAME")" || { nothing_known; return 1; }

  if [ -n "$missing" ] && container_exists "$CONTAINER_NAME"; then
    log "ERROR: the previous version cannot be put back: the containers of its parts are gone (${missing% }). The new version was left as it is."
    return 1
  fi

  remove_container "$CONTAINER_NAME"
  docker rename "$PREVIOUS_NAME" "$CONTAINER_NAME" || return 1
  settle_on_public
}

rollback_swap() {
  if [ "$SWAP_ACTIVE" != "1" ]; then return 0; fi

  SWAP_ACTIVE=0
  exec >&8 2>&9
  log "The new version did not take over; everything goes back to how it was."
  remove_container "$CANDIDATE_NAME"

  if container_exists "$PREVIOUS_NAME"; then
    bring_back_previous || return 0
  else
    # The first version of an app has nothing to go back to.
    if [ "$(label_of "$CONTAINER_NAME" squid.deployment || true)" = "$RUN_ID" ]; then remove_container "$CONTAINER_NAME"; fi

    settle_on_public || return 0
  fi

  remove_unused_network
}

# The version that is online counts when its public part answers and all its other parts are there and run.
live_is_complete() {
  local run missing name part status its

  live_is_healthy || return 1
  missing="$(missing_parts_of "$CONTAINER_NAME")" && [ -z "$missing" ] || return 1
  run="$(label_of "$CONTAINER_NAME" squid.deployment)" || return 1

  while read -r name part status its; do
    if [ -n "$name" ] && [ "$its" = "$run" ] && [ "$status" != "running" ]; then return 1; fi
  done <<< "$(internal_containers)"
}

recover_interrupted_swap() {
  local missing=""

  remove_container "$CANDIDATE_NAME"

  if container_exists "$PREVIOUS_NAME"; then
    log "A previous deployment was interrupted while replacing the running version; settling it first."

    if container_exists "$CONTAINER_NAME" && live_is_complete; then
      remove_container "$PREVIOUS_NAME"
    elif container_exists "$CONTAINER_NAME" && missing="$(missing_parts_of "$PREVIOUS_NAME")" && [ -n "$missing" ]; then
      log "The version before cannot be put back: the containers of its parts are gone (${missing% }). Going on with the one that is there."
      remove_container "$PREVIOUS_NAME"
    else
      bring_back_previous || fail "What the interrupted deployment left could not be settled; nothing was changed."
    fi
  fi

  settle_on_public || fail "It is not known what runs of this app on this server; nothing was changed."
}

# ---- The six steps ----

# Docker would say only that the name is taken.
require_own_names() {
  local i name names=("$CONTAINER_NAME" "$CANDIDATE_NAME" "$PREVIOUS_NAME")

  for i in $(internal_parts); do names+=("$(part_container "$i")" "$(part_container "$i").previous"); done

  for name in "${names[@]}"; do
    if container_exists "$name" && [ "$(label_of "$name" squid.app || true)" != "$CONTAINER_NAME" ]; then fail "There is a container named '$name' on this server that Squid did not make. Remove or rename it, then deploy again."; fi
  done
}

start_new_parts() {
  local i

  # From here on something of the new version runs.
  SWAP_ACTIVE=1

  for i in $(internal_parts); do
    if ! container_exists "$(part_container "$i")"; then start_part "$i"; fi
  done
}

# First its new name, then the stop: if this server dies in between, the name says what happened.
put_aside() {
  docker rename "$1" "$1.previous" || fail "The part '$2' that runs could not be renamed."
  log "Stopping the part '$2' of the running version."
  docker stop -t "$PART_STOP_SECONDS" "$1.previous" >/dev/null || fail "The part '$2' that runs could not be stopped."
}

replace_internal_parts() {
  local list name part status run i

  list="$(internal_containers)" || fail "Docker did not say which containers this app has."

  while read -r name part status run; do
    if [ -z "$name" ] || [ "$run" = "$RUN_ID" ]; then continue; fi

    put_aside "$name" "$part"

    for i in $(internal_parts); do
      if [ "${PART_NAMES[$i]}" = "$part" ]; then start_part "$i"; fi
    done
  done <<< "$list"
}

# An internal part often needs what the public one does when it starts, such as making tables. So one that is down when the public part answers is started once more, and only from then on counts.
start_watching_parts() {
  local i name

  RESTARTS_BEFORE=()

  for i in $(internal_parts); do
    name="$(part_container "$i")"

    if [ "$(container_status "$name")" != "running" ]; then docker restart -t "$PART_STOP_SECONDS" "$name" >/dev/null 2>&1 || true; fi

    RESTARTS_BEFORE[$i]="$(restart_count "$name")"
  done
}

# One restart is allowed and starts the time anew, as for the public part.
watch_parts() {
  local i now quiet_until=$((SECONDS + PARTS_WATCH_SECONDS)) restarted=" "

  while [ "$SECONDS" -lt "$quiet_until" ]; do
    sleep 1

    for i in $(internal_parts); do
      now="$(restart_count "$(part_container "$i")")"

      if [ -z "$now" ]; then continue; fi
      if [ -z "${RESTARTS_BEFORE[$i]}" ]; then RESTARTS_BEFORE[$i]="$now"; fi
      if [ "$now" = "${RESTARTS_BEFORE[$i]}" ]; then continue; fi

      case "$restarted" in
        *" $i "*) fail_unsteady_part "$i" ;;
      esac

      if [ "$now" -gt "$((RESTARTS_BEFORE[$i] + 1))" ]; then fail_unsteady_part "$i"; fi

      restarted="$restarted$i "
      RESTARTS_BEFORE[$i]="$now"
      quiet_until=$((SECONDS + PARTS_WATCH_SECONDS))
    done
  done

  for i in $(internal_parts); do
    if [ "$(container_status "$(part_container "$i")")" != "running" ]; then fail_unsteady_part "$i"; fi
  done
}

fail_unsteady_part() {
  local name

  name="$(part_container "$1")"
  HAS_ANSWERED=0

  if [ "$(container_status "$name")" = "running" ]; then HAS_ANSWERED=1; fi

  explain_unhealthy "$name" ""
  show_logs "$name"
  fail_part "$FAILURE_CODE" "$FAILURE_DETAIL" "$1" "The part '${PART_NAMES[$1]}' did not keep running. Every part has to run until it is stopped; one that does its work once and ends is not a part."
}

public_part_is_healthy() {
  wait_healthy "$CONTAINER_NAME" || return 1
  start_watching_parts
  stays_healthy "$CONTAINER_NAME"
}

replace_public_part() {
  local started=0

  if container_exists "$CONTAINER_NAME"; then
    record_previous_image_tag
    docker rename "$CONTAINER_NAME" "$PREVIOUS_NAME" || fail "The running version could not be renamed."
    docker stop "$PREVIOUS_NAME" >/dev/null || fail "The running version could not be stopped."
  fi

  HAS_ANSWERED=0

  if start_on_host_port; then started=1; fi

  if [ "$started" = "1" ] && public_part_is_healthy; then
    watch_parts

    if wait_healthy "$CONTAINER_NAME" 10; then return 0; fi
  fi

  if [ "$started" = "1" ]; then
    explain_unhealthy "$CONTAINER_NAME" "$HOST_PORT"
  elif port_was_taken; then
    FAILURE_CODE=port_taken
    FAILURE_DETAIL="$HOST_PORT"
  fi

  show_logs "$CONTAINER_NAME"
  fail_unhealthy "The new version could not take over port ${HOST_PORT}. Any previous version is being restored."
}

# The images of versions that are neither online nor the one before, and those of parts the app no longer has.
cleanup_part_images() {
  local repository tag part

  docker images --filter "reference=$CONTAINER_NAME.*" --format '{{.Repository}} {{.Tag}}' 2>/dev/null | while read -r repository tag; do
    part="${repository#"$CONTAINER_NAME."}"

    case "$part" in
      "$repository"|''|*[!a-z0-9-]*) continue ;;
    esac

    if is_internal_part "$part" && { [ "$tag" = "$IMAGE_TAG" ] || [ "$tag" = "$PREVIOUS_IMAGE_TAG" ]; }; then continue; fi

    docker rmi "$repository:$tag" >/dev/null 2>&1 || true
  done || true
}

finish() {
  SWAP_ACTIVE=0
  remove_container "$PREVIOUS_NAME"

  # Without it nothing goes back any more. While it is there its parts have to stay as well.
  if container_exists "$PREVIOUS_NAME"; then
    log "The previous version could not be removed; the next deployment does it."
  else
    settle_on_public || true
    cleanup_images
    cleanup_part_images
    remove_unused_network
  fi

  report publishResult port "$HOST_PORT" host "$(machine_address)"
  log "Deployed ${APP_NAME}: container '$CONTAINER_NAME' answers on port ${HOST_PORT}."
}

require_docker
require_http_client
require_own_names
recover_interrupted_swap
choose_host_port
prepare_image
ensure_network
start_new_parts
verify_candidate
replace_internal_parts
replace_public_part
finish
