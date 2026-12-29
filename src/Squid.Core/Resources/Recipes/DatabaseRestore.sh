
# ---- Restore -----------------------------------------------------------------------------------------------------------
# Never over what is there: into a second database, "app_restored". Only when that is complete the two change their names, in one transaction. The one from before stays as "app_before" until the next restore,
# and is in a new backup besides.
read_squid_var FROM "the backup to restore" {{FromB64}}

STEADY_SECONDS={{SteadySeconds}}
WAIT_SECONDS={{WaitSeconds}}

is_backup "$FROM" || fail "'$FROM' is not the name of a backup."

# What the app's containers are doing: all that is on its network beside the database. Empty when it does not run.
running_app() { docker ps --filter "network=$APP" --format '{{.Names}}' | sort | while read -r name; do if [ "$name" != "$NAME" ]; then docker container inspect --format '{{.Name}} {{.State.Status}} {{.State.StartedAt}}' "$name" 2>/dev/null || true; fi; done; }

# The app ran for a while without starting again.
is_steady() {
  local before

  before="$(running_app)"
  if [ -z "$before" ] || [ "$(printf '%s\n' "$before" | grep -vc ' running ')" != "0" ]; then return 1; fi

  sleep "$STEADY_SECONDS"
  [ "$(running_app)" = "$before" ]
}

# change_names TO_KEEP_AS NEW: the app loses its connections and makes new ones. One that comes in between is waited out and sent away the next time.
change_names() {
  local try

  for ((try = 1; try <= 10; try++)); do
    if administrate "SELECT count(pg_terminate_backend(pid, 5000)) FROM pg_stat_activity WHERE datname IN ('app', '$2'); ALTER DATABASE app RENAME TO $1; ALTER DATABASE $2 RENAME TO app;" >/dev/null; then return 0; fi
    sleep 1
  done

  return 1
}

drop() { administrate "DROP DATABASE IF EXISTS $1 WITH (FORCE)"; }

answers() { [ "$(in_database psql -X -q -t -A -U app -d app -c 'SELECT 1')" = "1" ]; }

SIZE="$(list_backups | awk -v name="$FROM" '$2 == name { print $1 }')"
if [ -z "$SIZE" ]; then refuse backup_gone; fi

# Somebody restoring a second time would otherwise lose what the first time put aside.
if ! write_backup "$FILE"; then
  if has_database app_before; then refuse backup_failed; fi
  log "WARNING: what is there now could not be backed up first. It stays in the database 'app_before'."
  FILE=""
fi

drop app_restored || fail "What a stopped restore left could not be removed."
drop app_before || fail "The database from before the last restore could not be removed."

# A dump is packed; eight times its size is what was measured.
NEEDED="$(size_of_database)"
if [ $((SIZE / 1024 * 8)) -gt "$NEEDED" ]; then NEEDED=$((SIZE / 1024 * 8)); fi
require_room "$NEEDED"

administrate "CREATE DATABASE app_restored OWNER app TEMPLATE template0" || fail "The second database could not be made."

if ! shown in_database pg_restore -U app --no-owner --exit-on-error -d app_restored "$BACKUPS/$FROM"; then
  drop app_restored || true
  refuse restore_failed
fi

in_database env PGOPTIONS="-c client_min_messages=error" vacuumdb -q -U app --analyze-only -d app_restored || true

RAN=""
if is_steady; then RAN=1; fi

if ! change_names app_before app_restored; then
  drop app_restored || true
  refuse restore_failed
fi

give_back() {
  change_names app_restored app_before || refuse not_given_back
  drop app_restored || true
  refuse "$1"
}

answers || give_back restore_failed

# One that was in trouble before is no measure. One that starts again once, because it lost its connections, is well.
if [ -n "$RAN" ]; then
  UNTIL=$((SECONDS + WAIT_SECONDS))
  until is_steady; do
    if [ "$SECONDS" -ge "$UNTIL" ]; then give_back app_not_well; fi
    sleep 1
  done
fi

end done size "$SIZE" saved "$FILE" backups "$(list_backups | awk '{ print $2 }')"
