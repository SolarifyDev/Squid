
# ---- The folder the app keeps ----------------------------------------------------------------------------------------
# Its files are in a Docker volume of the app, <container>-files-<number>. A new version gets a copy with the next number, made while no version runs, so the version before always has its own files
# to go back to. The volume of the version before stays as it was until the next publish; older ones go. Every volume has labels that say which app and folder it is for, and the container it was
# copied from. A volume is only ever removed when its exact name and its label both say that it is this app's.
KEEP_FOLDER=""
KNOWN_FILES=""
KEEP_LIMIT_MB={{KeepLimitMegabytes}}
KEEP_SPARE_MB=2048
LINE_BREAK=$'\n'
LIVE_ID=""
FILES_BEFORE=""
FILES_NEW=""
COPIED_FROM=""
FILES_MB=0
FILES_NAME=""
FILES_TO_COPY=0
FILES_MOUNT=()

read_optional_squid_var KEEP_FOLDER "the folder to keep" {{KeepFolderB64}}
read_optional_squid_var KNOWN_FILES "the files it kept here" {{KnownFilesB64}}

# The server has checked it. It is checked here too, because it becomes part of an option of docker.
case "$KEEP_FOLDER" in
  "") ;;
  [!/]*|/|*/|*[!A-Za-z0-9._/-]*|*//*) fail "The folder to keep, '$KEEP_FOLDER', is not the plain path of a folder." ;;
esac

case "$KEEP_FOLDER/" in
  */../*|*/./*|/proc/*|/sys/*|/dev/*|/etc/*|/run/*|/var/run/*|*docker.sock/*) fail "The folder '$KEEP_FOLDER' cannot be kept." ;;
esac

keeps_files() { [ -n "$KEEP_FOLDER" ]; }

docker_run_keeping() { {{RunWithoutFiles}} ${FILES_MOUNT[@]+"${FILES_MOUNT[@]}"} "$@"; }

# mount_of VOLUME FROM: the option that makes the volume, when it is not there, and shows it to the container as the folder.
mount_of() { printf 'type=volume,src=%s,dst=%s,volume-label=squid.app=%s,volume-label=squid.project=%s,volume-label=squid.environment=%s,volume-label=squid.files=%s,volume-label=squid.files.from=%s' "$1" "$KEEP_FOLDER" "$CONTAINER_NAME" "$PROJECT_ID" "$ENVIRONMENT_ID" "$KEEP_FOLDER" "$2"; }

# The volumes with files of this folder, the newest first. Fails when Docker does not say.
files_volumes() {
  local names name number

  names="$(docker volume ls -q --filter "label=squid.app=$CONTAINER_NAME" --filter "label=squid.files=$KEEP_FOLDER")" || return 1

  for name in $names; do
    number="${name#"$CONTAINER_NAME-files-"}"

    case "$number" in
      "$name"|''|*[!0-9]*) continue ;;
    esac

    printf '%s %s\n' "$number" "$name"
  done | sort -rn | cut -d' ' -f2
}

# The number after the highest one in use, whoever made the volume.
next_files_volume() {
  local names name number highest=0

  names="$(docker volume ls -q --filter "name=$CONTAINER_NAME-files-")" || return 1

  for name in $names; do
    number="${name#"$CONTAINER_NAME-files-"}"

    case "$number" in
      "$name"|''|*[!0-9]*|??????????*) continue ;;
    esac

    if [ "$((10#$number))" -gt "$highest" ]; then highest="$((10#$number))"; fi
  done

  printf '%s-files-%s' "$CONTAINER_NAME" "$((highest + 1))"
}

volume_label() { docker volume inspect --format "{{index .Labels \"$2\"}}" "$1" 2>/dev/null; }

# Docker refuses to remove a volume that a container has, also one that is stopped.
remove_files_volume() {
  if [ "$(volume_label "$1" squid.app || true)" = "$CONTAINER_NAME" ]; then docker volume rm "$1" >/dev/null 2>&1 || true; fi
}

# The volume the container CONTAINER has as the folder; empty when it has none.
volume_in() { docker container inspect --format "{{range .Mounts}}{{if and (eq .Type \"volume\") (eq .Destination \"$KEEP_FOLDER\")}}{{.Name}}{{ end }}{{ end }}" "$1"; }

# Asked in a way that tells "there is none" from "Docker does not say": without a container an app starts with other files.
find_live() { LIVE_ID="$(docker ps -aq --no-trunc --filter "name=^${CONTAINER_NAME}\$")"; }

is_one_of() {
  if [ -z "$1" ]; then return 1; fi

  case $'\n'"$2"$'\n' in
    *$'\n'"$1"$'\n'*) return 0 ;;
    *) return 1 ;;
  esac
}

# What a check or a copy that did not come to its end left. A copy made from the very container that is online was never that of a version that stayed online.
remove_leftover_files() {
  local volume

  if ! keeps_files; then return 0; fi

  if [ "$(docker container inspect --format '{{index .Config.Labels "squid.app"}}' "$CONTAINER_NAME-files-copy" 2>/dev/null || true)" = "$CONTAINER_NAME" ]; then remove_container "$CONTAINER_NAME-files-copy"; fi

  remove_files_volume "$CONTAINER_NAME-files-check"

  if ! find_live || [ -z "$LIVE_ID" ]; then return 0; fi

  for volume in $(files_volumes || true); do
    if [ "$(volume_label "$volume" squid.files.from || true)" = "$LIVE_ID" ]; then remove_files_volume "$volume"; fi
  done
}

fail_unclear() { fail_because kept_files_unclear "" "$1 Squid does not guess which files are the right ones, so nothing was changed. On this server, look at them and remove what you do not need ('docker volume rm NAME'), then publish again."; }

# Squid remembers the volumes it made. When none of this folder is there any more, starting the app would look as if all went well, with its data gone.
fail_if_files_are_gone() {
  local folder volume

  while read -r folder volume; do
    if [ "$folder" != "$KEEP_FOLDER" ]; then continue; fi

    fail_because kept_files_gone "" "The files kept in '$KEEP_FOLDER' are not on this server any more: the Docker volume '$volume' is not there. The app would start with an empty folder, so nothing was changed. Bring the volume back. If the files are lost, say so on the app's page in Squid; the next publish then starts with an empty folder."
  done <<< "$KNOWN_FILES"
}

find_kept_files() {
  local volumes

  if ! keeps_files; then return 0; fi

  remove_container "$CANDIDATE_NAME"
  remove_leftover_files
  find_live && volumes="$(files_volumes)" || fail "Docker did not say which files this app has; nothing was changed."

  if [ -n "$LIVE_ID" ]; then
    FILES_BEFORE="$(volume_in "$LIVE_ID")" || fail "Docker did not say which files the running version has; nothing was changed."

    if is_one_of "$FILES_BEFORE" "$volumes"; then return 0; fi

    FILES_BEFORE=""

    if [ -n "$volumes" ]; then fail_unclear "The running version does not use the kept files of '$KEEP_FOLDER', but there are some: ${volumes//$LINE_BREAK/, }."; fi

    fail_if_files_are_gone
    return 0
  fi

  case "$volumes" in
    *$'\n'*) fail_unclear "The app has no container on this server, but several volumes with files of '$KEEP_FOLDER': ${volumes//$LINE_BREAK/, }." ;;
  esac

  if [ -z "$volumes" ]; then fail_if_files_are_gone; fi
  FILES_BEFORE="$volumes"
}

# The running version's folder as an archive. "/." is what is in the folder, also when it is a link.
files_as_archive() { docker cp "$LIVE_ID:$KEEP_FOLDER/." -; }

# The same with the folder itself, which has an owner and rights too.
folder_as_archive() { docker cp -L "$LIVE_ID:$KEEP_FOLDER" -; }

# Read once while the running version is still online, and no further than the limit: how much it is decides how long the app is offline.
measure_kept_files() {
  local errors bytes limit=$((KEEP_LIMIT_MB * 1024 * 1024)) said

  if ! keeps_files || [ -z "$LIVE_ID" ]; then return 0; fi

  errors="$(mktemp)"
  bytes="$({ files_as_archive 2>"$errors" | head -c "$((limit + 1))" || true; } | wc -c | tr -d ' ')"
  said="$(cat "$errors")"
  rm -f "$errors"

  if [ "$bytes" = "0" ]; then
    case "$said" in
      *"o such container:path"*|*"ould not find the file"*) log "The running version has no folder '$KEEP_FOLDER' yet, so there are no files to take along."; return 0 ;;
    esac

    shown printf '%s\n' "$said"
    fail "The files in '$KEEP_FOLDER' of the running version could not be read; nothing was changed."
  fi

  if [ "$bytes" -gt "$limit" ]; then
    fail_because kept_files_too_large "$KEEP_LIMIT_MB" "The folder '$KEEP_FOLDER' holds more than $KEEP_LIMIT_MB MB. The app would be offline for too long while it is copied, so nothing was changed. Remove what is not needed, or keep a smaller folder."
  fi

  # What the folder is called in an archive of its own: the name of its target when it is a link. The beginning of the archive is enough.
  FILES_NAME="$({ folder_as_archive 2>/dev/null | head -c 4096 | tar -tf - 2>/dev/null || true; } | head -n 1)"
  FILES_NAME="${FILES_NAME%/}"

  case "$FILES_NAME" in
    ''|.|..|*[!A-Za-z0-9._-]*) fail "The folder '$KEEP_FOLDER' of the running version could not be read as a folder; nothing was changed." ;;
  esac

  FILES_TO_COPY=1
  FILES_MB=$((bytes / 1024 / 1024 + 1))
}

unusable() { fail_because keep_folder_unusable "$1" "$2 The version that was running (if any) was left untouched."; }

# The new version is checked with a folder of its own, never with the real files. What the image has there says whether the folder can be kept at all.
use_empty_folder() {
  local image user workdir program inside entries header mode owner

  if ! keeps_files; then return 0; fi

  image="$(docker image inspect --format '{{.Config.User}}|{{.Config.WorkingDir}}|{{if .Config.Entrypoint}}{{index .Config.Entrypoint 0}}{{else if .Config.Cmd}}{{index .Config.Cmd 0}}{{ end }}|{{range $path, $_ := .Config.Volumes}}{{$path}} {{ end }}' "$IMAGE")" || fail "Docker did not say how the image is made."
  IFS='|' read -r user workdir program inside <<< "$image"

  for inside in $inside; do
    case "$inside" in
      "$KEEP_FOLDER"/*) unusable volume_inside "The Dockerfile has a VOLUME line for '$inside', which is inside the folder '$KEEP_FOLDER'. Its files would be left behind. Keep '$inside', or remove that line." ;;
    esac
  done

  FILES_MOUNT=(--mount "$(mount_of "$CONTAINER_NAME-files-check" check)")
  make_copy_container "${FILES_MOUNT[1]}"
  entries="$({ docker cp "$CONTAINER_NAME-files-copy:$KEEP_FOLDER/." - 2>/dev/null | tar -tf - 2>/dev/null | head -n 2 || true; } | wc -l | tr -d ' ')"
  # Of the archive's first entry, the folder itself, its rights and its owner in octal digits.
  header="$({ docker cp "$CONTAINER_NAME-files-copy:$KEEP_FOLDER/." - 2>/dev/null | head -c 116 || true; } | tail -c 16 | tr -c '0-7' ' ')"
  remove_container "$CONTAINER_NAME-files-copy"

  if [ "$entries" -gt 1 ]; then
    case "$workdir/" in
      "$KEEP_FOLDER"/*) unusable holds_program "The folder '$KEEP_FOLDER' holds the program itself, so its old files would hide every new version. Keep the folder below it that the app writes to." ;;
    esac

    log "The project has files of its own in '$KEEP_FOLDER'. Once files are kept, those are used and not the ones of a new version."
  fi

  case "$program" in
    "$KEEP_FOLDER"/*) unusable holds_program "The folder '$KEEP_FOLDER' holds the program itself, so its old files would hide every new version. Keep another folder." ;;
  esac

  case "$user" in
    ''|root|root:*|0|0:*) return 0 ;;
  esac

  read -r mode owner <<< "$header" || true

  # Only when it is certain: the folder is root's, and neither its group nor others may write.
  case "$mode $owner" in
    *[0145][0145]" "0000000) unusable not_writable "The app runs as the user '$user', who may not write in '$KEEP_FOLDER'. Add this line to the Dockerfile, before its USER line: RUN mkdir -p $KEEP_FOLDER && chown $user $KEEP_FOLDER" ;;
  esac
}

# A container that is never started: files can be copied into a volume through it, whatever the image has in it.
make_copy_container() {
  remove_container "$CONTAINER_NAME-files-copy"
  docker create --name "$CONTAINER_NAME-files-copy" --label "squid.app=$CONTAINER_NAME" --network none --mount "$1" "$IMAGE" never-started >/dev/null || fail "Docker could not make the folder '$KEEP_FOLDER' for the new version."
}

require_room_for_files() {
  local folder free

  if keeps_files; then remove_files_volume "$CONTAINER_NAME-files-check"; fi
  if [ "$FILES_TO_COPY" != "1" ]; then return 0; fi

  folder="$(docker info --format '{{.DockerRootDir}}' 2>/dev/null || true)"
  free="$(df -Pk "${folder:-/nowhere}" 2>/dev/null | awk 'NR == 2 && $4 ~ /^[0-9]+$/ { print int($4 / 1024) }' || true)"

  if [ -n "$free" ] && [ "$free" -lt "$((FILES_MB + KEEP_SPARE_MB))" ]; then
    fail_because server_too_small disk "This server has $free MB of free disk space for Docker. Copying the kept files needs $((FILES_MB + KEEP_SPARE_MB)) MB, so nothing was changed."
  fi
}

# Docker leaves out the owner and the rights of the folder it copies into, so it copies into the one above. That one is ours, so nothing the image has can lead the files elsewhere.
copy_files() { folder_as_archive | docker cp - "$CONTAINER_NAME-files-copy:/squid-kept"; }

# Between the stop of the old version and the start of the new one: nobody writes now.
take_files_over() {
  local from="${LIVE_ID:-none}"

  if ! keeps_files; then return 0; fi

  if [ -z "$LIVE_ID" ] && [ -n "$FILES_BEFORE" ]; then
    log "The app had no container on this server; it goes on with the files that were kept in '$FILES_BEFORE'."
    FILES_MOUNT=(--mount "type=volume,src=$FILES_BEFORE,dst=$KEEP_FOLDER,volume-nocopy=true")
    return 0
  fi

  COPIED_FROM="$LIVE_ID"
  FILES_NEW="$(next_files_volume)" || fail "Docker did not say which volumes there are."

  # The first files are those the image has in the folder.
  FILES_MOUNT=(--mount "$(mount_of "$FILES_NEW" "$from")")

  if [ "$FILES_TO_COPY" != "1" ]; then return 0; fi

  # And from then on exactly the ones of the version before: without the image's, some that were deleted would come back.
  FILES_MOUNT[1]="${FILES_MOUNT[1]},volume-nocopy=true"
  log "Copying the files in '$KEEP_FOLDER' for the new version (about $FILES_MB MB)."
  make_copy_container "${FILES_MOUNT[1]/,dst=$KEEP_FOLDER,/,dst=/squid-kept/$FILES_NAME,}"

  # In the background, so that a script that is stopped goes back at once.
  shown copy_files &
  WORK_PID=$!
  wait "$WORK_PID" || fail "The files in '$KEEP_FOLDER' could not be copied. The new version is not started without them."
  WORK_PID=""
  remove_container "$CONTAINER_NAME-files-copy"
}

# When the script ends, however it does. After a success there is nothing left to do here.
settle_files() {
  if ! keeps_files; then return 0; fi

  if [ -n "$FILES_NEW" ]; then
    remove_leftover_files
    remove_files_volume "$FILES_NEW"

    if [ -n "$COPIED_FROM" ] && [ "$LIVE_ID" = "$COPIED_FROM" ]; then log "The version before has its own files again, as they were when it was stopped. What was written since then is not among them."; fi
    return 0
  fi

  remove_leftover_files
}

# The new version is online. The files of the one before stay, older ones go.
keep_new_files() {
  local volumes volume current seen=0 before=""

  if ! keeps_files; then return 0; fi

  FILES_NEW=""
  current="$(volume_in "$CONTAINER_NAME")" && volumes="$(files_volumes)" || return 0

  if ! is_one_of "$current" "$volumes"; then return 0; fi

  for volume in $volumes; do
    if [ "$volume" = "$current" ]; then seen=1; continue; fi
    if [ "$seen" = "0" ]; then continue; fi
    if [ -z "$before" ]; then before="$volume"; continue; fi

    remove_files_volume "$volume"
  done

  report keptFiles folder "$KEEP_FOLDER" volume "$current" before "$before"
  log "The files in '$KEEP_FOLDER' are kept in the Docker volume '$current'. This is no backup."
}
