
# ---- Project without a Dockerfile: built with the one Squid wrote -----------------------------------------------------
APP_NAME={{AppName}}
CONTAINER_NAME_BASE={{ContainerNameBase}}
CONTAINER_PORT={{ContainerPort}}
HEALTH_PATH={{HealthPath}}
HEALTH_TIMEOUT_SECONDS={{HealthTimeoutSeconds}}
BUILD_SUB_PATH={{BuildSubPath}}
BUILD_TIMEOUT_SECONDS={{BuildTimeoutSeconds}}
LEAST_FREE_MEMORY_MB={{LeastFreeMemoryMegabytes}}
LEAST_FREE_DISK_MB={{LeastFreeDiskMegabytes}}
PUBLIC_PREFIXES={{PublicPrefixes}}
NODE_TO_TELL={{NodeToTell}}
WATCH_SECONDS=5

read_squid_var DOCKERFILE "the Dockerfile" {{DockerfileB64}}
read_squid_var INSTALL_DIR "the folder the package was extracted into" {{InstallDirB64}}
read_squid_var PROJECT_ID "the project id" {{ProjectIdB64}}
read_squid_var ENVIRONMENT_ID "the environment id" {{EnvironmentIdB64}}
read_squid_var HOST_PORT "the host port" {{HostPortB64}}
read_optional_squid_var HEALTH_PATH "the health check path" {{HealthPathInputB64}}
read_squid_var RELEASE_VERSION "the release number" {{ReleaseVersionB64}}

prepare_image() {
  open_build_folder
  keep_only_what_may_be_built

  IMAGE_REPO="$CONTAINER_NAME"
  IMAGE_TAG="$(docker_tag "$RELEASE_VERSION")"
  IMAGE="${IMAGE_REPO}:${IMAGE_TAG}"
  BUILD_CHECKSUM="$(build_checksum)"

  if reuse_built_image; then return 0; fi

  require_room
  build_image
  remove_older_leftovers
}

# The project's folder, which has to be the one the package was extracted into: this script removes files in it.
open_build_folder() {
  local top folder

  BUILD_DIR="${INSTALL_DIR%/}"
  if [ -n "$BUILD_SUB_PATH" ]; then BUILD_DIR="$BUILD_DIR/$BUILD_SUB_PATH"; fi

  [ -f "$BUILD_DIR/package.json" ] || fail "No package.json was found in the build folder; the package was not extracted where the recipe expected."

  top="$(cd "${INSTALL_DIR%/}" && pwd -P)"
  folder="$(cd "$BUILD_DIR" && pwd -P)"
  [ "$folder" = "$top${BUILD_SUB_PATH:+/$BUILD_SUB_PATH}" ] || fail "The project's folder is a link to another place. Upload the project itself."
}

# ---- What reaches the build ----
# Files that often hold passwords are written anew with only the lines that may be public, or left out. A line is kept or dropped whole and never interpreted. Each file is
# removed first and then created, so nothing is ever written through a link; a link itself is left out, because it can point at any file of the server.
keep_only_what_may_be_built() {
  local file ignore=$'**/.git\n**/node_modules\n**/.env*\n**/.npmrc\n**/bunfig.toml\n'

  for file in .env .env.local .env.production .env.production.local; do
    if keep_lines "$file" public_lines; then ignore="$ignore!$file"$'\n'; fi
  done

  if keep_lines .npmrc harmless_npm_lines; then ignore="$ignore!.npmrc"$'\n'; fi
  if keep_lines bunfig.toml settings_without_a_login; then ignore="$ignore!bunfig.toml"$'\n'; fi

  rm -rf "$BUILD_DIR/.dockerignore"
  write_new "$BUILD_DIR/.dockerignore" "$ignore"
}

# keep_lines FILE FILTER: leaves only what FILTER lets through; false when there is nothing left.
keep_lines() {
  local path="$BUILD_DIR/$1" kept

  if [ -L "$path" ]; then rm -f "$path"; fi
  if [ ! -f "$path" ]; then return 1; fi

  # Programs that read these files end a line at a bare carriage return too, so what follows one is judged as a line of its own.
  kept="$(tr '\r\000' '\n\n' < "$path" | LC_ALL=C "$2" || true)"
  rm -f "$path"

  if [ -z "$kept" ]; then return 1; fi

  write_new "$path" "$kept"$'\n'
}

write_new() { (set -o noclobber; printf '%s' "$2" > "$1") || fail "The file ${1##*/} could not be written in the build folder."; }

public_lines() { grep -E "^[[:space:]]*(export[[:space:]]+)?($PUBLIC_PREFIXES)[A-Za-z0-9_]+[[:space:]]*="; }

# Settings that say how to install, and a registry whose address has no login in it.
harmless_npm_lines() {
  grep -E \
    -e '^[[:space:]]*(legacy-peer-deps|strict-peer-deps|engine-strict|ignore-scripts|install-links|install-strategy|prefer-dedupe|save-exact|fund|audit|progress|package-lock)[[:space:]]*(=[[:space:]]*[A-Za-z0-9._-]*[[:space:]]*)?$' \
    -e '^[[:space:]]*(@[A-Za-z0-9._~-]+:)?registry[[:space:]]*=[[:space:]]*"?https?://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._~/%-]*)?"?[[:space:]]*$'
}

# This file has sections, so a line alone means nothing: it is kept as it is, or not at all.
settings_without_a_login() {
  local text
  text="$(cat)"

  case "$(printf '%s' "$text" | tr '[:upper:]' '[:lower:]')" in
    *token*|*password*|*username*|*'$'*|*://*@*) log "bunfig.toml holds a login, so it is not used for the build." >&2; return 1 ;;
  esac

  printf '%s' "$text"
}

# ---- Built already? ----
# One number for everything the build is made from: the Dockerfile and every file's path, content and whether it can be run. Empty when it cannot be told, and then it is built.
build_checksum() {
  local sum sha256=(sha256sum)

  if ! command -v sha256sum >/dev/null 2>&1; then sha256=(shasum -a 256); fi

  sum="$(
    cd "$BUILD_DIR" || exit 1
    export LC_ALL=C
    files() { find . \( -name .git -o -name node_modules \) -prune -o "$@"; }

    {
      printf '%s\n' "$DOCKERFILE" &&
      files -type f -print0 | sort -z | xargs -0 "${sha256[@]}" &&
      files -type f -perm -100 -print | sort &&
      files -type l -print0 | sort -z | while IFS= read -r -d '' path; do printf '%s -> %s\n' "$path" "$(readlink "$path")"; done
    } 2>/dev/null | "${sha256[@]}" | cut -c1-64
  )" || sum=""

  printf '%s' "$sum"
}

# An image of this app that was built from the same files is used again. So going back to a version whose image was kept never builds it anew, with packages that may be newer.
reuse_built_image() {
  local id

  if [ -z "$BUILD_CHECKSUM" ]; then return 1; fi

  id="$(docker images -q --filter "label=squid.app=$CONTAINER_NAME" --filter "label=squid.build=$BUILD_CHECKSUM" 2>/dev/null | head -n 1 || true)"

  if [ -z "$id" ] || ! docker tag "$id" "$IMAGE" 2>/dev/null; then return 1; fi

  log "This version was built here before, so its image is used again."
}

# ---- Room ----
# What cannot be read refuses nothing: only a server that surely cannot build is told so before it tries.
require_room() {
  local free folder

  free="$(awk '/^(MemAvailable|SwapFree):/ { sum += $2; if ($1 == "MemAvailable:") seen = 1 } END { if (seen) print int(sum / 1024) }' /proc/meminfo 2>/dev/null || true)"

  if [ -n "$free" ] && [ "$free" -lt "$LEAST_FREE_MEMORY_MB" ]; then
    fail_because server_too_small memory "This server has $free MB of free memory, and building the app needs at least $LEAST_FREE_MEMORY_MB MB."
  fi

  folder="$(docker info --format '{{.DockerRootDir}}' 2>/dev/null || true)"
  free="$(df -Pk "${folder:-/nowhere}" 2>/dev/null | awk 'NR == 2 && $4 ~ /^[0-9]+$/ { print int($4 / 1024) }' || true)"

  if [ -n "$free" ] && [ "$free" -lt "$LEAST_FREE_DISK_MB" ]; then
    fail_because server_too_small disk "This server has $free MB of free disk space for Docker, and building the app needs at least $LEAST_FREE_DISK_MB MB."
  fi
}

# ---- The build ----
# Everything the build printed was shown once its reader ended. One that still waits, for something that kept the output open, is not waited for.
end_of_output() {
  ended_within 10 "$1" || kill $(with_children "$1") 2>/dev/null || true
}

build_image() {
  local work status=0 deadline=$((SECONDS + BUILD_TIMEOUT_SECONDS)) reader said

  work="$(mktemp -d)"
  mkfifo "$work/output"
  printf '%s' "$DOCKERFILE" > "$work/Dockerfile"

  log "Building image $IMAGE"
  shown cat "$work/output" | tee "$work/log" &
  reader=$!
  docker build -t "$IMAGE" --build-arg "SQUID_APP=$CONTAINER_NAME" --label "squid.app=$CONTAINER_NAME" --label "squid.build=$BUILD_CHECKSUM" -f - "$BUILD_DIR" < "$work/Dockerfile" > "$work/output" 2>&1 &
  WORK_PID=$!

  while kill -0 "$WORK_PID" 2>/dev/null; do
    if [ "$SECONDS" -ge "$deadline" ]; then
      stop_work
      end_of_output "$reader"
      rm -rf "$work"
      fail_because build_too_long "$((BUILD_TIMEOUT_SECONDS / 60))" "The build was stopped after $((BUILD_TIMEOUT_SECONDS / 60)) minutes."
    fi

    sleep 1
  done

  wait "$WORK_PID" || status=$?
  WORK_PID=""
  end_of_output "$reader"
  said="$(tail -n 400 "$work/log")"
  rm -rf "$work"

  if [ "$status" != "0" ]; then explain_failed_build "$status" "$said"; fi
}

# explain_failed_build STATUS OUTPUT. Only the last line is Docker's own; everything above it is what the project's programs printed.
explain_failed_build() {
  local last="${2##*$'\n'}" exit_code="$1"

  # The older builder ends as the step ended; BuildKit ends with 1 and names the step's code.
  case "$last" in
    *"exit code: "*) exit_code="${last##*exit code: }" ;;
  esac

  case "$2" in
    *"no space left on device"*|*"No space left on device"*) fail_because server_too_small disk "The disk of this server is full, so the app could not be built." ;;
  esac

  case "$exit_code:$last:$2" in
    137:*|*"cannot allocate memory"*|134:*"JavaScript heap out of memory"*) fail_because server_too_small memory "This server has too little memory to build the app." ;;
  esac

  fail_because build_failed "$NODE_TO_TELL" "The app could not be built. The lines above say which step failed."
}

# The older builder leaves the image the project was built in without a name, which makes the next build fast. The newest stays; older ones go, only this app's, and
# none that a container uses. Docker does not always remove the images below one with it; they are then without a name themselves, so it is asked again until nothing changes.
remove_older_leftovers() {
  local id older before=""

  while older="$(docker images -q --filter dangling=true --filter "label=squid.app=$CONTAINER_NAME" 2>/dev/null | tail -n +2 || true)" && [ "$older" != "$before" ]; do
    for id in $older; do docker rmi "$id" >/dev/null 2>&1 || true; done

    before="$older"
  done
}

start_container() {
  {{DockerRun}} -d --name "$1" --restart unless-stopped --label "squid.app=$CONTAINER_NAME" -p "$2" "$IMAGE"
}
