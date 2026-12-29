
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
PROJECT_FILE={{ProjectFile}}
REFUSES_LOGINS_OF_PACKAGES={{RefusesLoginsOfPackages}}
LEFT_OUT=''
BUILD_AGAIN=''
WATCH_SECONDS=5

read_squid_var DOCKERFILE "the Dockerfile" {{DockerfileB64}}
read_optional_squid_var LEFT_OUT "what is left out of the build" {{LeftOutB64}}
read_squid_var INSTALL_DIR "the folder the package was extracted into" {{InstallDirB64}}
read_squid_var PROJECT_ID "the project id" {{ProjectIdB64}}
read_squid_var ENVIRONMENT_ID "the environment id" {{EnvironmentIdB64}}
read_squid_var HOST_PORT "the host port" {{HostPortB64}}
read_optional_squid_var CONTAINER_PORT "the port the app listens on" {{ContainerPortInputB64}}
read_optional_squid_var HEALTH_PATH "the health check path" {{HealthPathInputB64}}
read_squid_var RELEASE_VERSION "the release number" {{ReleaseVersionB64}}
read_optional_squid_var BUILD_AGAIN "whether it is built again" {{BuildAgainB64}}

prepare_image() {
  open_build_folder
  refuse_logins_of_packages
  keep_only_what_may_be_built

  IMAGE_REPO="$CONTAINER_NAME"
  IMAGE_TAG="$(docker_tag "$RELEASE_VERSION")"
  IMAGE="${IMAGE_REPO}:${IMAGE_TAG}"
  BUILD_CHECKSUM="$(build_checksum)"

  if reuse_built_image; then return 0; fi

  require_room
  build_image
}

# The project's folder, which has to be the one the package was extracted into: this script removes files in it.
open_build_folder() {
  local top folder

  BUILD_DIR="${INSTALL_DIR%/}"
  if [ -n "$BUILD_SUB_PATH" ]; then BUILD_DIR="$BUILD_DIR/$BUILD_SUB_PATH"; fi

  [ -z "$PROJECT_FILE" ] || [ -f "$BUILD_DIR/$PROJECT_FILE" ] || fail "No $PROJECT_FILE was found in the build folder; the package was not extracted where the recipe expected."

  top="$(cd "${INSTALL_DIR%/}" && pwd -P)"
  folder="$(cd "$BUILD_DIR" && pwd -P)"
  [ "$folder" = "$top${BUILD_SUB_PATH:+/$BUILD_SUB_PATH}" ] || fail "The project's folder is a link to another place. Upload the project itself."
}

# Lists of packages are needed for the build and cannot be cut, so one with a login stops it. Only the file is named: the line holds the password.
refuse_logins_of_packages() {
  local file

  if [ -z "$REFUSES_LOGINS_OF_PACKAGES" ]; then return 0; fi

  while IFS= read -r -d '' file; do
    if holds_login_for_packages "$file"; then
      file="${file#"$BUILD_DIR/"}"
      case "$file" in *[!A-Za-z0-9._/-]*) file="A list of packages" ;; esac
      fail "$file holds a login for packages, and Squid cannot give the build a password yet. Add a Dockerfile to the project."
    fi
  done < <(find "$BUILD_DIR" \( -name .venv -o -name venv -o -name node_modules -o -name .git \) -prune -o -type f \( -name '*.txt' -o -name '*.in' -o -name '*.toml' -o -name '*.lock' -o -name '*.pip' -o -name '*.list' -o -name '*.cfg' -o -name 'requirements*' -o -name setup.py -o -name Pipfile -o -iname nuget.config -o -name '*.csproj' -o -name '*.props' -o -name '*.targets' \) -print0)
}

holds_login_for_packages() {
  local address='https?://[^/[:space:]"'"'"']*@' quote='["'"'"']?' value="value[[:space:]]*=[[:space:]]*[\"']([^%\"']|%[^%\"']*[\"']|%[^%\"']*%[^\"'])"

  # One tag on each line. A name between two % is one of a variable, and an address with a name alone is how some hosts of Git write it.
  case "$1" in
    *.[Cc][Oo][Nn][Ff][Ii][Gg]) tr -d '\000' < "$1" | tr '\r\n>' '  \n' | grep -Eqi -e "$address" -e "password[\"'][^<]*$value" -e "$value[^<]*password[\"']" ;;
    *.csproj|*.props|*.targets) tr -d '\000' < "$1" | grep -Eqi 'https?://[^/@[:space:]"]*:[^/@[:space:]"]*@' ;;
    *) grep -Ei -e "^[[:space:]]*(-i|-f|--index-url|--extra-index-url|--find-links)[[:space:]=]+$quote$address" -e "(git\+|hg\+|svn\+|bzr\+|@[[:space:]]*|^[[:space:]]*(-e[[:space:]]+)?$quote)$address" -e "(url|links|registry|git)$quote[[:space:]]*=.*$address" "$1" | grep -Eqiv '^[[:space:]]*#|https?://git@' ;;
  esac
}
