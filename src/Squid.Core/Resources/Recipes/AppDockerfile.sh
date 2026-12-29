
# ---- Project without a Dockerfile: built with the one the app was given -------------------------------------------------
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
NODE_TO_TELL=''
BUILD_AGAIN=''
WATCH_SECONDS=5

read_squid_var DOCKERFILE "the Dockerfile" {{DockerfileB64}}
read_squid_var INSTALL_DIR "the folder the package was extracted into" {{InstallDirB64}}
read_squid_var PROJECT_ID "the project id" {{ProjectIdB64}}
read_squid_var ENVIRONMENT_ID "the environment id" {{EnvironmentIdB64}}
read_squid_var HOST_PORT "the host port" {{HostPortB64}}
read_optional_squid_var CONTAINER_PORT "the port the app listens on" {{ContainerPortInputB64}}
read_optional_squid_var HEALTH_PATH "the health check path" {{HealthPathInputB64}}
read_squid_var RELEASE_VERSION "the release number" {{ReleaseVersionB64}}
read_optional_squid_var BUILD_AGAIN "whether it is built again" {{BuildAgainB64}}

prepare_image() {
  log "The project has no Dockerfile of its own, so the one this app was given is built (SHA-256 {{DockerfileSha256}})."

  open_build_folder
  keep_only_what_may_be_built_nor_is_ignored

  IMAGE_REPO="$CONTAINER_NAME"
  IMAGE_TAG="$(docker_tag "$RELEASE_VERSION")"
  IMAGE="${IMAGE_REPO}:${IMAGE_TAG}"
  BUILD_CHECKSUM="$(build_checksum)"

  if ! reuse_built_image; then
    require_room
    build_image
  fi{{LookForPort}}
}

# The project's folder, which has to be the one the package was extracted into: this script removes files in it.
open_build_folder() {
  local top folder

  BUILD_DIR="${INSTALL_DIR%/}"
  if [ -n "$BUILD_SUB_PATH" ]; then BUILD_DIR="$BUILD_DIR/$BUILD_SUB_PATH"; fi

  [ -d "$BUILD_DIR" ] || fail "The project's folder was not found; the package was not extracted where the recipe expected."

  top="$(cd "${INSTALL_DIR%/}" && pwd -P)"
  folder="$(cd "$BUILD_DIR" && pwd -P)"
  [ "$folder" = "$top${BUILD_SUB_PATH:+/$BUILD_SUB_PATH}" ] || fail "The project's folder is a link to another place. Upload the project itself."
}

# What the project leaves out of a build stays out. Its lines come first, because the last one that fits a file decides.
keep_only_what_may_be_built_nor_is_ignored() {
  local path="$BUILD_DIR/.dockerignore" project="" squid

  if [ -f "$path" ] && [ ! -L "$path" ]; then project="$(tr -d '\000' < "$path")"$'\n'; fi

  keep_only_what_may_be_built

  squid="$(cat "$path")"
  rm -f "$path"
  write_new "$path" "$project$squid"$'\n'
}
