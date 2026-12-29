# ---- The database of an app ------------------------------------------------------------------------------------------
# A PostgreSQL container of the app's own on this server, <container>-database, with its files in the volume <container>-database-data. It runs before the app's step. Only what is on the app's own
# Docker network reaches it: no port of the server is opened. One that runs is left alone, so publishing never interrupts it.
#
# The app signs in as "app", which owns the database "app" and nothing else. The administrator's password is made up here and kept nowhere: that account is only used from inside the container, and
# the app must not have it, because the backups lie beside the database.
#
# An empty database in place of a full one would look as if all went well. So the volume is only ever made when neither this server nor Squid knows of one, and nothing here removes one.
VARIABLES_FILE={{VariablesFile}}
PASSWORD=""

[ -f "$VARIABLES_FILE" ] || fail "The deployment did not give this script the password of the database."

while read -r name encoded; do
  if [ "$name" = "Password" ]; then read_optional_squid_var PASSWORD "the password of the database" "$encoded"; fi
done < "$VARIABLES_FILE"

rm -f "$VARIABLES_FILE"

DATABASE=""
KNOWN_VOLUME=""
ELSEWHERE=""
SERVER_NAME=""
PROJECT_ID=""
ENVIRONMENT_ID=""

read_optional_squid_var DATABASE "the kind of database" {{DatabaseB64}}

if [ -z "$DATABASE" ]; then
  log "This app has no database made by Squid in this environment."
  exit 0
fi

read_optional_squid_var KNOWN_VOLUME "the volume of the database" {{KnownVolumeB64}}
read_optional_squid_var ELSEWHERE "the servers with a database of this app" {{ElsewhereB64}}
read_optional_squid_var SERVER_NAME "the name of this server" {{ServerNameB64}}
read_squid_var PROJECT_ID "the project id" {{ProjectIdB64}}
read_squid_var ENVIRONMENT_ID "the environment id" {{EnvironmentIdB64}}
SERVER_NAME="${SERVER_NAME:-$(hostname 2>/dev/null || true)}"

if [ "$DATABASE" != "postgresql" ]; then fail "This version of Squid cannot make a database of the kind '$DATABASE'."; fi

require_number "The project id" "$PROJECT_ID"
require_number "The environment id" "$ENVIRONMENT_ID"

# It becomes part of a statement and of an address.
case "$PASSWORD" in
  ''|*[!A-Za-z0-9]*) fail "The password of the database is missing, or has other characters than letters and digits. It is the project's variable '{{PasswordVariable}}'." ;;
esac

APP={{ContainerNameBase}}-p${PROJECT_ID}-e${ENVIRONMENT_ID}
NAME="$APP-database"
VOLUME="$NAME-data"
BACKUPS="$NAME-backups"
NETWORK="$APP"
MEMORY_MB={{MemoryMegabytes}}
READY_SECONDS={{ReadySeconds}}
PASSWORD_FILE=""
LABELS=(--label "squid.database=$APP" --label "squid.project=$PROJECT_ID" --label "squid.environment=$ENVIRONMENT_ID")

trap 'if [ -n "$PASSWORD_FILE" ]; then rm -f "$PASSWORD_FILE"; fi' EXIT

command -v docker >/dev/null 2>&1 || fail_because no_docker "" "Docker is required on this target but 'docker' was not found on the PATH. Install Docker on the target, then deploy again."
docker info >/dev/null 2>&1 || fail_because docker_unreachable "" "Docker is installed on this target but the Docker daemon cannot be reached by this user. Start it, or give this user access to it, then deploy again."

is_line_of() {
  case $'\n'"$2"$'\n' in
    *$'\n'"$1"$'\n'*) return 0 ;;
    *) return 1 ;;
  esac
}

# Asked in a way that tells "there is none" from "Docker does not say".
volume_exists() {
  local names

  names="$(docker volume ls -q --filter "name=$1")" || fail "Docker did not say which volumes there are; nothing was changed."
  is_line_of "$1" "$names"
}

require_own_volume() {
  local owner

  owner="$(docker volume inspect --format '{{index .Labels "squid.database"}} {{index .Labels "squid.project"}} {{index .Labels "squid.environment"}}' "$1")" || fail "Docker did not say whose volume '$1' is; nothing was changed."

  if [ "$owner" != "$APP $PROJECT_ID $ENVIRONMENT_ID" ]; then fail "There is a Docker volume named '$1' on this server that Squid did not make for this app. Rename or remove it, then deploy again."; fi
}

# The state of the database's container; empty when there is none.
container_state() {
  local found

  found="$(docker ps -a --filter "name=^${NAME}\$" --format '{{.State}} {{.Label "squid.database"}}')" || fail "Docker did not say whether the database runs; nothing was changed."

  if [ -z "$found" ]; then return 0; fi
  if [ "${found#* }" != "$APP" ]; then fail "There is a container named '$NAME' on this server that Squid did not make for this app. Rename or remove it, then deploy again."; fi

  printf '%s' "${found%% *}"
}

ensure_network() {
  local errors names

  names="$(docker network ls --format '{{.Name}}' --filter "name=$NETWORK")" || fail "Docker did not say which networks there are; nothing was changed."

  if is_line_of "$NETWORK" "$names"; then
    [ "$(docker network inspect --format '{{index .Labels "squid.app"}}' "$NETWORK")" = "$APP" ] || fail "There is a Docker network named '$NETWORK' on this server that Squid did not make. Remove or rename it, then deploy again."
    return 0
  fi

  if errors="$(docker network create --label "squid.app=$APP" "$NETWORK" 2>&1 >/dev/null)"; then return 0; fi

  shown printf '%s\n' "$errors"
  fail "Docker could not make a network for the app and its database. When it has no address range left, remove networks nobody uses ('docker network ls' lists them) or give Docker more ranges (default-address-pools), then deploy again."
}

fail_if_expected() {
  if [ -n "$KNOWN_VOLUME" ]; then
    fail_because database_files_gone "" "The database of this app is not on the server '$SERVER_NAME' any more: the Docker volume '$KNOWN_VOLUME' is not there. The app would start with an empty one, so nothing was changed. Bring the volume back. If the data is lost, say so on the app's page in Squid, then publish again."
  fi

  if [ -n "$ELSEWHERE" ]; then
    fail_because database_elsewhere "" "The database of this app is on the server '$ELSEWHERE' and not on '$SERVER_NAME'. The app would start here with an empty one, so nothing was changed. Publish it to '$ELSEWHERE'. If the data there is not needed any more, say so on the app's page in Squid, then publish again."
  fi
}

ensure_image() {
  if docker image inspect "$IMAGE" >/dev/null 2>&1; then return 0; fi

  log "Downloading $IMAGE."
  shown docker pull -q "$IMAGE" || fail "The image '$IMAGE' could not be downloaded; nothing was changed. Docker's reason is above."
}

say_when_memory_is_short() {
  local free

  free="$(awk '/^MemAvailable:/ { print int($2 / 1024) }' /proc/meminfo 2>/dev/null || true)"

  if [ -n "$free" ] && [ "$free" -lt "$MEMORY_MB" ]; then log "WARNING: this server has $free MB of memory free, and the database may use up to $MEMORY_MB MB. If the app or the database is stopped for lack of memory, give the server more."; fi
}

make_volumes() {
  if volume_exists "$VOLUME"; then
    require_own_volume "$VOLUME"
  else
    fail_if_expected
    IMAGE="postgres:{{Version}}-alpine"
    ensure_image
    say_when_memory_is_short
    docker volume create "${LABELS[@]}" --label "squid.database.version={{Version}}" "$VOLUME" >/dev/null || fail "Docker could not make a volume for the database."
    log "Made a new, empty database."
  fi

  # Its files can only be read by the version that wrote them.
  VERSION="$(docker volume inspect --format '{{index .Labels "squid.database.version"}}' "$VOLUME")" || fail "Docker did not say which version the database has; nothing was changed."
  require_number "The version of the database" "$VERSION"
  IMAGE="postgres:${VERSION}-alpine"
  report databaseVolume volume "$VOLUME" version "$VERSION" project "$PROJECT_ID" environment "$ENVIRONMENT_ID"

  if volume_exists "$BACKUPS"; then require_own_volume "$BACKUPS"; else docker volume create "${LABELS[@]}" "$BACKUPS" >/dev/null || fail "Docker could not make a volume for the backups."; fi
}

create_container() {
  ensure_image

  docker create --name "$NAME" "${LABELS[@]}" --network "$NETWORK" --network-alias "{{HostName}}" --restart unless-stopped --stop-timeout {{StopSeconds}} --memory "${MEMORY_MB}m" --shm-size 128m \
    --security-opt no-new-privileges --log-opt max-size=10m --log-opt max-file=3 \
    --mount "type=volume,src=$VOLUME,dst=/var/lib/postgresql/data" --mount "type=volume,src=$BACKUPS,dst=/squid-backups" \
    --env PGDATA=/var/lib/postgresql/data --env POSTGRES_PASSWORD_FILE=/squid-administrator --env "POSTGRES_INITDB_ARGS=--encoding=UTF8 --locale=C.UTF-8" "$IMAGE" >/dev/null || fail "Docker could not make the container of the database."

  PASSWORD_FILE="$(umask 077 && mktemp)"
  head -c 64 /dev/urandom | base64 | tr -cd 'A-Za-z0-9' > "$PASSWORD_FILE"
  docker cp "$PASSWORD_FILE" "$NAME:/squid-administrator" >/dev/null 2>&1 || fail "Docker could not prepare the container of the database."
  rm -f "$PASSWORD_FILE"
  PASSWORD_FILE=""
}

run_container() {
  local state

  state="$(container_state)"

  # Never started: a run that was stopped before it had the password file.
  if [ "$state" = "created" ]; then
    docker rm "$NAME" >/dev/null || fail "Docker could not remove the container a stopped deployment left."
    state=""
  fi

  if [ -z "$state" ]; then create_container; fi

  case "$(docker container inspect --format '{{range $name, $_ := .NetworkSettings.Networks}} {{$name}} {{ end }}' "$NAME")" in
    *" $NETWORK "*) ;;
    *) docker network connect --alias "{{HostName}}" "$NETWORK" "$NAME" || fail "Docker could not connect the database to the network of the app." ;;
  esac

  if [ "$state" != "running" ]; then docker start "$NAME" >/dev/null || fail "Docker could not start the database."; fi
}

# Over TCP: while the image makes a new database it only answers inside the container.
wait_ready() {
  local until=$((SECONDS + READY_SECONDS))

  while ! docker exec "$NAME" pg_isready -q -h 127.0.0.1 -U postgres >/dev/null 2>&1; do
    if [ "$SECONDS" -ge "$until" ]; then
      log "Last log lines of $NAME:"
      shown docker logs --tail 40 "$NAME" || true
      fail_because database_not_ready "" "The database did not become ready within $READY_SECONDS seconds. Its last log lines are above. The app was left as it was, and nothing of the data was removed."
    fi

    sleep 1
  done
}

# As the administrator, reading statements. What fails is not written to the database's log with its text, which can hold the password.
administrate() { { printf 'SET log_min_error_statement = panic;\n'; cat; } | docker exec -i -u postgres "$NAME" psql -X -q -t -A -v ON_ERROR_STOP=1 -d postgres; }

ensure_account() {
  local found

  found="$(printf "SELECT 'account' FROM pg_roles WHERE rolname = 'app' UNION ALL SELECT 'database' FROM pg_database WHERE datname = 'app';\n" | administrate)" || fail "The database did not say which accounts it has."

  if ! is_line_of account "$found"; then printf "CREATE ROLE app LOGIN PASSWORD '%s';\n" "$PASSWORD" | administrate || fail "The app's account could not be made in the database."; fi
  if ! is_line_of database "$found"; then printf 'CREATE DATABASE app OWNER app;\n' | administrate || fail "The app's database could not be made."; fi
}

# As the app does it. Not over 127.0.0.1: there the image asks nobody for a password.
require_password_fits() {
  if printf '%s\n' "$PASSWORD" | docker exec -i "$NAME" sh -c 'IFS= read -r PGPASSWORD; export PGPASSWORD; exec psql -X -w -h "$(hostname -i | cut -d" " -f1)" -U app -d app -c "SELECT 1"' >/dev/null 2>&1; then return 0; fi

  fail_because database_password_wrong "" "The database is there and does not accept the password Squid has for it, the project's variable '{{PasswordVariable}}'. Somebody changed one of them, or the database belongs to another installation of Squid. Give the variable its earlier value on the Variables page, then publish again. The app and its data were left as they were."
}

container_state >/dev/null
make_volumes
ensure_network
run_container
wait_ready
ensure_account
require_password_fits
log "The database runs: PostgreSQL $VERSION in the container '$NAME', its files in the volume '$VOLUME'."
