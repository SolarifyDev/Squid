
# ---- Delete the database of an app, with its backups -------------------------------------------------------------------
# Only what was asked for, by exact names, and only when the labels say that it is the database of this very app and environment. All of that is known before anything is removed. What is gone already is as
# good as deleted, so one that was stopped in between ends well the next time.
read_squid_var NAME "the container of the database" {{ContainerB64}}
read_squid_var OWNER "the app of the database" {{OwnerB64}}

APP="${NAME%-database}"
VOLUMES=("$NAME-data" "$NAME-backups")
HOST="{{HostName}}"

# end STATE [KEY VALUE ...]: the one thing the server reads.
end() { report databaseAnswer state "$@"; exit 0; }
refuse() { end failed code "$@"; }

is_line_of() {
  case $'\n'"$2"$'\n' in
    *$'\n'"$1"$'\n'*) return 0 ;;
    *) return 1 ;;
  esac
}

command -v docker >/dev/null 2>&1 || fail "Docker was not found on this server."

FOUND="$(docker ps -a --filter "name=^${NAME}\$" --format '{{.Label "squid.database"}}/{{.Label "squid.project"}}/{{.Label "squid.environment"}}')" || fail "Docker did not say whether the database is there."
if [ -n "$FOUND" ] && [ "$FOUND" != "$APP/$OWNER" ]; then refuse database_not_there; fi

NAMES="$(docker volume ls -q --filter "name=$NAME")" || fail "Docker did not say which volumes there are."
THERE=()

for volume in "${VOLUMES[@]}"; do
  if ! is_line_of "$volume" "$NAMES"; then continue; fi

  LABELS="$(docker volume inspect --format '{{index .Labels "squid.database"}}/{{index .Labels "squid.project"}}/{{index .Labels "squid.environment"}}' "$volume")" || fail "Docker did not say whose volume '$volume' is."
  if [ "$LABELS" != "$APP/$OWNER" ]; then refuse database_not_there; fi

  USERS="$(docker ps -a --filter "volume=$volume" --format '{{.Names}}')" || fail "Docker did not say which containers have the volume '$volume'."
  USERS="$(printf '%s\n' "$USERS" | grep -vxF -- "$NAME" || true)"
  if [ -n "$USERS" ]; then refuse database_in_use usedBy "$USERS"; fi

  THERE+=("$volume")
done

# An app of one part is on this network only while it has the database. The parts of an app always are, so for them it counts whether they were given its address. A stopped one counts too: it may be started.
NEIGHBOURS="$(docker ps -a --filter "network=$APP" --format '{{.Names}} {{.Label "squid.part"}}')" || fail "Docker did not say which containers are beside the database."
USERS=""

while read -r name part; do
  if [ -z "$name" ] || [ "$name" = "$NAME" ]; then continue; fi

  if [ -n "$part" ]; then
    SETTINGS="$(docker container inspect --format '{{json .Config.Env}}' "$name")" || fail "Docker did not say whether '$name' uses the database."
    case "$SETTINGS" in *"$HOST"*) ;; *) continue ;; esac
  fi

  USERS="$USERS$name"$'\n'
done <<< "$NEIGHBOURS"

if [ -n "$USERS" ]; then refuse database_in_use usedBy "$USERS"; fi

# It has the time it was made with to write everything down. Should Docker not remove a volume after all, the data is whole.
if [ -n "$FOUND" ]; then
  docker stop "$NAME" >/dev/null || fail "Docker did not stop the database."
  docker rm "$NAME" >/dev/null || fail "Docker did not remove the container of the database."
fi

for volume in ${THERE[@]+"${THERE[@]}"}; do docker volume rm "$volume" >/dev/null || fail "Docker did not remove the volume '$volume'."; done

# Docker has only so many of them. One that somebody is on stays, and the next publish makes it again.
if [ -z "$(docker ps -aq --filter "network=$APP" || echo unknown)" ] && [ "$(docker network inspect --format '{{index .Labels "squid.app"}}' "$APP" 2>/dev/null || true)" = "$APP" ]; then
  docker network rm "$APP" >/dev/null 2>&1 || log "The Docker network '$APP' could not be removed. Nobody uses it."
fi

end done
