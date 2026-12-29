# ---- An app of several parts, each built from a Dockerfile of the package ------------------------------------------------
APP_NAME={{AppName}}
CONTAINER_NAME_BASE={{ContainerNameBase}}
CONTAINER_PORT={{ContainerPort}}
HEALTH_PATH={{HealthPath}}
HEALTH_TIMEOUT_SECONDS={{HealthTimeoutSeconds}}
BUILD_SUB_PATH={{BuildSubPath}}
WATCH_SECONDS=5

read_squid_var INSTALL_DIR "the folder the package was extracted into" {{InstallDirB64}}
read_squid_var PROJECT_ID "the project id" {{ProjectIdB64}}
read_squid_var ENVIRONMENT_ID "the environment id" {{EnvironmentIdB64}}
read_squid_var DEPLOYMENT_ID "the deployment id" {{DeploymentIdB64}}
read_squid_var HOST_PORT "the host port" {{HostPortB64}}
read_optional_squid_var CONTAINER_PORT "the port the app listens on" {{ContainerPortInputB64}}
read_optional_squid_var HEALTH_PATH "the health check path" {{HealthPathInputB64}}
read_squid_var RELEASE_VERSION "the release number" {{ReleaseVersionB64}}

# The parts, one place in each list. What a person or the project wrote (paths, the stage, the command) comes in Base64 and is only ever used quoted.
PART_NAMES=()
PART_DOCKERFILES=()
PART_FOLDERS=()
PART_STAGES=()
PART_COMMANDS=()
PART_IMAGES=()
PUBLIC_PART=0

# add_part NAME DOCKERFILE FOLDER STAGE COMMAND: the command as words, each in Base64 and '-' for an empty one.
add_part() {
  local dockerfile="" folder="" stage=""

  read_squid_var dockerfile "the Dockerfile of the part '$1'" "$2"
  read_optional_squid_var folder "the folder of the part '$1'" "$3"
  read_optional_squid_var stage "the stage of the part '$1'" "$4"

  PART_NAMES+=("$1")
  PART_DOCKERFILES+=("$dockerfile")
  PART_FOLDERS+=("$folder")
  PART_STAGES+=("$stage")
  PART_COMMANDS+=("$5")
  PART_IMAGES+=("")
}

{{Parts}}

# in_package PATH: where it really is, when that is in the package. A link in an archive can point anywhere on this server.
in_package() {
  local real

  real="$(readlink -f "$1" 2>/dev/null)" || return 1

  case "$real" in
    "$PACKAGE_DIR"|"$PACKAGE_DIR"/*) printf '%s' "$real" ;;
    *) return 1 ;;
  esac
}

# Before anything is built, so that a part that cannot be is known at once.
find_build_files() {
  local i path

  for i in "${!PART_NAMES[@]}"; do
    path="${PART_FOLDERS[$i]}"
    PART_FOLDERS[$i]="$(in_package "$PACKAGE_DIR${path:+/$path}")" && [ -d "${PART_FOLDERS[$i]}" ] || fail_part unknown "" "$i" "The folder '$path' of the part '${PART_NAMES[$i]}' is not in this version of the project. Add it, or change the parts."

    path="${PART_DOCKERFILES[$i]}"
    PART_DOCKERFILES[$i]="$(in_package "$PACKAGE_DIR/$path")" && [ -f "${PART_DOCKERFILES[$i]}" ] || fail_part unknown "" "$i" "The Dockerfile '$path' of the part '${PART_NAMES[$i]}' is not in this version of the project. Add it, or change the parts; an empty list of parts publishes the app as one program."
  done
}

# Parts that differ only in their command run the same image.
use_same_image() {
  local other

  for other in "${!PART_NAMES[@]}"; do
    if [ -z "${PART_IMAGES[$other]}" ] || [ "${PART_DOCKERFILES[$other]}" != "${PART_DOCKERFILES[$1]}" ] || [ "${PART_FOLDERS[$other]}" != "${PART_FOLDERS[$1]}" ] || [ "${PART_STAGES[$other]}" != "${PART_STAGES[$1]}" ]; then continue; fi

    PART_IMAGES[$1]="${PART_IMAGES[$other]}"
    log "The part '${PART_NAMES[$1]}' runs the image of the part '${PART_NAMES[$other]}'."
    return 0
  done

  return 1
}

build_part() {
  local image="$CONTAINER_NAME" options

  if [ -n "${PART_IMAGES[$1]}" ] || use_same_image "$1"; then return 0; fi
  if [ "$1" != "$PUBLIC_PART" ]; then image="$CONTAINER_NAME.${PART_NAMES[$1]}"; fi

  image="$image:$IMAGE_TAG"
  options=(-t "$image" -f "${PART_DOCKERFILES[$1]}")

  if [ -n "${PART_STAGES[$1]}" ]; then options+=(--target "${PART_STAGES[$1]}"); fi

  log "Building image $image for the part '${PART_NAMES[$1]}'"
  shown docker build "${options[@]}" "${PART_FOLDERS[$1]}" || fail_part build_failed "" "$1" "docker build failed for the part '${PART_NAMES[$1]}' ($image)."

  PART_IMAGES[$1]="$image"
}

prepare_image() {
  local i

  BUILD_DIR="${INSTALL_DIR%/}"

  if [ -n "$BUILD_SUB_PATH" ]; then BUILD_DIR="$BUILD_DIR/$BUILD_SUB_PATH"; fi

  PACKAGE_DIR="$(readlink -f "$INSTALL_DIR" 2>/dev/null)" && PACKAGE_DIR="$(in_package "$BUILD_DIR")" && [ -d "$PACKAGE_DIR" ] || fail "The package was not extracted where the recipe expected."

  IMAGE_REPO="$CONTAINER_NAME"
  IMAGE_TAG="$(docker_tag "$RELEASE_VERSION")"

  find_build_files
  renew_file_times

  # The public part first, so that an image it shares has the app's own name.
  build_part "$PUBLIC_PART"{{LookForPort}}

  for i in "${!PART_NAMES[@]}"; do build_part "$i"; done
}
