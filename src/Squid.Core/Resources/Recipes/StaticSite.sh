
# ---- Static site: served by a Caddy container -----------------------------------------------------------------------
APP_NAME={{AppName}}
CONTAINER_NAME_BASE={{ContainerNameBase}}
CONTAINER_PORT={{ContainerPort}}
HEALTH_PATH={{HealthPath}}
HEALTH_TIMEOUT_SECONDS={{HealthTimeoutSeconds}}
SITE_SUB_PATH={{SiteSubPath}}
SERVER_IMAGE={{ServerImage}}
IMAGE_REPO=""
# The web server is known to run, and the site cannot crash it.
WATCH_SECONDS=0

read_squid_var INSTALL_DIR "the folder the package was extracted into" {{InstallDirB64}}
read_squid_var PROJECT_ID "the project id" {{ProjectIdB64}}
read_squid_var ENVIRONMENT_ID "the environment id" {{EnvironmentIdB64}}
read_squid_var HOST_PORT "the host port" {{HostPortB64}}
read_optional_squid_var HEALTH_PATH "the health check path" {{HealthPathInputB64}}

prepare_image() {
  SITE_DIR="${INSTALL_DIR%/}"

  if [ -n "$SITE_SUB_PATH" ]; then SITE_DIR="$SITE_DIR/$SITE_SUB_PATH"; fi

  [ -f "$SITE_DIR/index.html" ] || fail "index.html was not found in the site folder; the package was not extracted where the recipe expected."

  say_what_is_left_out
  IMAGE="$SERVER_IMAGE"
}

# hidden_files FOLDER [ACTION ...]: what a site does not serve. Everything whose name begins with a dot, with all that is below it, but not .well-known at the top.
HIDDEN_FILES='hidden_files() { folder="$1"; shift; (cd "$folder" && LC_ALL=C find . -mindepth 1 -name ".*" ! -path ./.well-known -prune "$@"); }'
eval "$HIDDEN_FILES"

# Only for the log: what is served is decided in the container, which does not start when it cannot do it.
say_what_is_left_out() {
  local count
  count="$(hidden_files "$SITE_DIR" -print0 2>/dev/null | tr -dc '\0' | wc -c | tr -d ' ' || true)"

  if [ "${count:-0}" = "0" ]; then return 0; fi

  log "Not part of the site, because the name begins with a dot: $count. The first of them:"
  shown hidden_files "$SITE_DIR" -print | head -n 5 || true
}

# Runs in the container, each time before the web server does. Links are copied as links, so one to something that is left out leads nowhere. What find says of a command it ran differs
# from one find to another, so it is looked at again afterwards.
SERVE_SITE="$HIDDEN_FILES"'
hidden_files /srv -exec rm -rf {} + || true
left="$(hidden_files /srv -print)" || left=unknown
if [ -n "$left" ]; then echo "The files that are not part of the site could not be left out." >&2; exit 1; fi
exec caddy file-server --root /srv --listen "$0"'

# The site is copied into the container (docker cp takes the path as one argument), not bind-mounted: a mount option string cannot hold every character a path can.
start_container() {
  docker create --name "$1" --restart unless-stopped --label "squid.app=$CONTAINER_NAME" -p "$2" \
    "$IMAGE" sh -c "$SERVE_SITE" ":$CONTAINER_PORT" >/dev/null \
    && docker cp "$SITE_DIR/." "$1:/srv" \
    && docker start "$1"
}
