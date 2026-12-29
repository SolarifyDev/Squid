
# ---- The database of an app, looked after between deployments ----------------------------------------------------------
# Only ever the one container it was asked for, by its exact name, and only when its labels say that it is the database of this very app and environment. A container that does not run is not started: somebody
# stopped it, or it cannot run.
#
# The dumps are read and written as the app's own account. What an app put into its database can hold statements that run as whoever reads it back, and the administrator could reach the server's files.
read_squid_var NAME "the container of the database" {{ContainerB64}}
read_squid_var OWNER "the app of the database" {{OwnerB64}}
read_squid_var FILE "the name of the backup" {{FileB64}}

BACKUPS=/squid-backups
APP="${NAME%-database}"

# end STATE [KEY VALUE ...]: the one thing the server reads.
end() { report databaseAnswer state "$@"; exit 0; }
refuse() { end failed code "$@"; }

# Its name is also part of a path.
is_backup() { [[ "$1" =~ ^[0-9]{8}-[0-9]{6}-[0-9]+\.dump$ ]]; }

in_database() { docker exec "$NAME" "$@"; }
administrate() { in_database env PGOPTIONS="-c client_min_messages=error" psql -X -q -t -A -v ON_ERROR_STOP=1 -U postgres -d postgres -c "$1"; }

find_database() {
  local found

  command -v docker >/dev/null 2>&1 || fail "Docker was not found on this server."
  found="$(docker ps -a --filter "name=^${NAME}\$" --format '{{.State}} {{.Label "squid.database"}}/{{.Label "squid.project"}}/{{.Label "squid.environment"}}')" || fail "Docker did not say whether the database runs."

  case "$found" in
    "running $APP/$OWNER") ;;
    *" $APP/$OWNER") refuse database_not_running ;;
    *) refuse database_not_there ;;
  esac
}

has_database() { [ "$(administrate "SELECT 1 FROM pg_database WHERE datname = '$1'")" = "1" ]; }

# Lines of "bytes name", the oldest first.
list_backups() {
  local size name

  in_database sh -c 'cd "$0" && for file in *.dump; do if [ -f "$file" ]; then stat -c "%s %n" "$file"; fi; done' "$BACKUPS" | while read -r size name; do
    if is_backup "$name"; then printf '%s %s\n' "$size" "$name"; fi
  done
}

# require_room KILOBYTES: what stays free afterwards is 2 GB or a tenth of the disk, whichever is more. The app and the server itself need it.
require_room() {
  local disk total free spare

  disk="$(in_database df -Pk "$BACKUPS" | awk 'NR == 2 { print $2, $4 }')"
  read -r total free <<< "$disk"
  require_number "The size of the disk" "$total"
  require_number "The free space of the disk" "$free"

  spare=$((total / 10))
  if [ "$spare" -lt {{SpareKilobytes}} ]; then spare={{SpareKilobytes}}; fi
  if [ $((free - $1)) -lt "$spare" ]; then refuse no_room free $((free / 1024)) needed $((($1 + spare) / 1024)); fi
}

size_of_database() { administrate "SELECT pg_database_size('app') / 1024"; }

# Under another name until it was read to its end: a dump that was cut off still lists what should be in it.
write_backup() {
  local last

  # A backup is never written over.
  in_database test ! -e "$BACKUPS/$1" || return 1

  in_database find "$BACKUPS" -maxdepth 1 -type f -name '*.dump.partial' -delete || fail "The backup a stopped run left could not be removed."

  last="$(list_backups | tail -n 1)"
  if [ -n "$last" ]; then require_room $((${last%% *} * 3 / 2 / 1024 + 1)); else require_room "$(size_of_database)"; fi

  shown in_database sh -c 'umask 077; exec pg_dump -U app -Fc -f "$0" app' "$BACKUPS/$1.partial" || return 1
  shown in_database pg_restore -f /dev/null "$BACKUPS/$1.partial" || return 1
  in_database sync || return 1
  in_database mv "$BACKUPS/$1.partial" "$BACKUPS/$1"
}

is_backup "$FILE" || fail "'$FILE' is not the name of a backup."
find_database
