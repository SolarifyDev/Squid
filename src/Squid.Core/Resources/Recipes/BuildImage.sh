
# ---- What reaches the build ----
# Files that often hold passwords are written anew with only the lines that may be public, or left out. A line is kept or dropped whole and never interpreted. Each file is
# removed first and then created, so nothing is ever written through a link; a link itself is left out, because it can point at any file of the server.
keep_only_what_may_be_built() {
  local file ignore=$'**/.git\n**/node_modules\n**/.env*\n**/.npmrc\n**/bunfig.toml\n**/pnpm-workspace.yaml\n**/.yarnrc*\n'"${LEFT_OUT:+$LEFT_OUT$'\n'}"

  for file in .env .env.local .env.production .env.production.local; do
    if keep_lines "$file" public_lines; then ignore="$ignore!$file"$'\n'; fi
  done

  if keep_lines .npmrc harmless_npm_lines; then ignore="$ignore!.npmrc"$'\n'; fi
  if keep_lines bunfig.toml settings_without_a_login; then ignore="$ignore!bunfig.toml"$'\n'; fi
  if keep_lines pnpm-workspace.yaml workspace_without_a_login; then ignore="$ignore!pnpm-workspace.yaml"$'\n'; fi
  if keep_lines .yarnrc harmless_yarn_lines; then ignore="$ignore!.yarnrc"$'\n'; fi
  if keep_lines .yarnrc.yml yarn_settings_without_a_login; then ignore="$ignore!.yarnrc.yml"$'\n'; fi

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

# Settings that say how to install, some of which have to be as they were when the lock file was made, and a registry whose address has no login in it.
harmless_npm_lines() {
  grep -E \
    -e '^[[:space:]]*(legacy-peer-deps|strict-peer-deps|engine-strict|ignore-scripts|install-links|install-strategy|prefer-dedupe|save-exact|fund|audit|progress|package-lock)[[:space:]]*(=[[:space:]]*[A-Za-z0-9._-]*[[:space:]]*)?$' \
    -e '^[[:space:]]*(auto-install-peers|dedupe-direct-deps|dedupe-peer-dependents|exclude-links-from-lockfile|hoist|hoist-workspace-packages|inject-workspace-packages|link-workspace-packages|node-linker|prefer-workspace-packages|resolution-mode|resolve-peers-from-workspace-root|shamefully-hoist|shared-workspace-lockfile|strict-peer-dependencies)[[:space:]]*=[[:space:]]*[A-Za-z0-9._-]*[[:space:]]*$' \
    -e '^[[:space:]]*(public-)?hoist-pattern\[\][[:space:]]*=[[:space:]]*"?[A-Za-z0-9._@/*!-]*"?[[:space:]]*$' \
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

# Reads everything, unlike grep -q: a program that writes to one which has stopped reading fails, and that failure would mean "nothing found".
has_line() { [ -n "$(grep -Ei "$@")" ]; }

# Names the packages of the project next to its settings, so it cannot be cut either.
workspace_without_a_login() {
  local text
  text="$(cat)"

  if printf '%s' "$text" | has_line 'https?://[^/[:space:]]*@|://[^/[:space:]]*:[^/[:space:]]*@|:_(auth|authtoken|password)|tokenhelper'; then
    log "pnpm-workspace.yaml holds a login, so it is not used for the build." >&2
    return 1
  fi

  printf '%s' "$text"
}

harmless_yarn_lines() {
  grep -E \
    -e '^(yarn-path|network-timeout|network-concurrency|ignore-engines|ignore-optional|ignore-platform|ignore-scripts|workspaces-experimental|workspaces-nohoist-experimental|--(install|add)\.[a-z-]+)[[:space:]]+"?[A-Za-z0-9._/-]*"?[[:space:]]*$' \
    -e '^"?(@[A-Za-z0-9._~-]+:)?registry"?[[:space:]]+"?https?://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._~/%-]*)?"?[[:space:]]*$'
}

# A login that is empty when nobody gives one is none.
yarn_settings_without_a_login() {
  local text
  text="$(cat)"

  if printf '%s' "$text" | sed -E 's/npmAuth(Token|Ident)"?[[:space:]]*:[[:space:]]*["'"'"']?\$\{[A-Za-z0-9_]+:?-\}//g' | has_line 'npmAuth(Token|Ident)|https?://[^/[:space:]]*@|://[^/[:space:]]*:[^/[:space:]]*@|:_(auth|authtoken|password)'; then
    log ".yarnrc.yml holds a login, so it is not used for the build." >&2
    return 1
  fi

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
      printf '%s\n' "$DOCKERFILE" "$RELEASE_VERSION" &&
      files -type f -print0 | sort -z | xargs -0 "${sha256[@]}" &&
      files -type f -perm -100 -print | sort &&
      files -type l -print0 | sort -z | while IFS= read -r -d '' path; do printf '%s -> %s\n' "$path" "$(readlink "$path")"; done
    } 2>/dev/null | "${sha256[@]}" | cut -c1-64
  )" || sum=""

  printf '%s' "$sum"
}

# An image of this app that was built for the same version from the same files is used again. So going back to a version whose image was kept never builds it anew, with packages that may be newer.
# A person can ask for a version to be built anew. Then only an image of that same request is used again. The one with the version's name goes first: a newer one without it was built and did not work.
reuse_built_image() {
  local id

  # The version it was asked for, a space, and what names the request.
  case "$BUILD_AGAIN" in
    "$RELEASE_VERSION "*) BUILD_AGAIN="${BUILD_AGAIN##* }" ;;
    *) BUILD_AGAIN='' ;;
  esac

  give_name_back

  if [ -z "$BUILD_CHECKSUM" ]; then return 1; fi

  id="$(built_image "$IMAGE")"
  if [ -z "$id" ]; then id="$(built_image)"; fi

  if [ -z "$id" ] || ! docker tag "$id" "$IMAGE" 2>/dev/null; then return 1; fi

  log "This version was built here before, so its image is used again."
}

# built_image [IMAGE]: the newest of the images that fit, or this one if it does.
built_image() {
  docker images -q ${BUILD_AGAIN:+--filter "label=squid.build-again=$BUILD_AGAIN"} --filter "label=squid.app=$CONTAINER_NAME" --filter "label=squid.build=$BUILD_CHECKSUM" "$@" 2>/dev/null | head -n 1 || true
}

# A version that is built anew takes the name of its image from the one that is online. When the new one does not work the old one stays online, without its name: it gets it back here.
give_name_back() {
  local online
  online="$(docker container inspect --format '{{.Image}} {{.Config.Image}}' "$CONTAINER_NAME" 2>/dev/null || true)"

  case "${online#* }" in
    "$IMAGE_REPO:"*) docker tag "${online%% *}" "${online#* }" 2>/dev/null || true ;;
  esac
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

  renew_file_times
  log "Building image $IMAGE${BUILD_AGAIN:+ anew, as asked}"
  shown cat "$work/output" | tee "$work/log" &
  reader=$!
  docker build -t "$IMAGE" ${BUILD_AGAIN:+--no-cache --label "squid.build-again=$BUILD_AGAIN"} --build-arg "SQUID_APP=$CONTAINER_NAME" --build-arg "SQUID_VERSION=$RELEASE_VERSION" --label "squid.app=$CONTAINER_NAME" --label "squid.build=$BUILD_CHECKSUM" -f - "$BUILD_DIR" < "$work/Dockerfile" > "$work/output" 2>&1 &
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

start_container() {
  {{DockerRun}} -d --name "$1" --restart unless-stopped --label "squid.app=$CONTAINER_NAME" -p "$2" "$IMAGE"
}
