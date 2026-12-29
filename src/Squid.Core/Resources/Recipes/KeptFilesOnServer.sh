
# ---- Kept files of an app: look at one volume, or delete it ------------------------------------------------------------
# Only ever the one volume it was asked for, by its exact name, and only when its labels say that it holds the files of this very app and environment. Docker itself refuses to remove a volume a container
# has, also a stopped one, so nothing that comes online in between can lose its files.
DELETE={{Delete}}

read_squid_var VOLUME "the volume" {{VolumeB64}}
read_squid_var OWNER "the app of the volume" {{OwnerB64}}

# answer STATE [KEY VALUE ...]: the one thing the server reads.
answer() { report keptFilesAnswer state "$@"; exit 0; }

command -v docker >/dev/null 2>&1 || fail "Docker was not found on this server."
VOLUMES="$(docker volume ls -q --filter "name=$VOLUME")" || fail "Docker did not say which volumes there are."

case $'\n'"$VOLUMES"$'\n' in
  *$'\n'"$VOLUME"$'\n'*) ;;
  *) answer missing ;;
esac

LABELS="$(docker volume inspect --format '{{index .Labels "squid.project"}}/{{index .Labels "squid.environment"}}/{{if index .Labels "squid.files"}}files{{ end }}' "$VOLUME")" || fail "Docker did not say whose volume '$VOLUME' is."

if [ "$LABELS" != "$OWNER/files" ]; then answer foreign; fi

USERS="$(docker ps -a --filter "volume=$VOLUME" --format '{{.Names}}')" || fail "Docker did not say which containers have the volume '$VOLUME'."

if [ "$DELETE" = "1" ]; then
  if [ -n "$USERS" ]; then answer used usedBy "$USERS"; fi

  docker volume rm "$VOLUME" >/dev/null || fail "Docker did not remove the volume '$VOLUME'."
  answer deleted
fi

# Docker measures every volume for this, which can take minutes on a full server. Without a size the rest is still worth telling.
SIZE_SECONDS=15
SIZES="$(mktemp)"
trap 'rm -f "$SIZES"' EXIT
docker system df -v --format '{{range .Volumes}}{{.Name}} {{.Size}}{{ println }}{{ end }}' >"$SIZES" 2>/dev/null &
MEASURING=$!
for (( TENTHS = SIZE_SECONDS * 10; TENTHS > 0; TENTHS-- )); do
  if ! kill -0 "$MEASURING" 2>/dev/null; then break; fi
  sleep 0.1
done
kill "$MEASURING" 2>/dev/null || true
wait "$MEASURING" 2>/dev/null || true
SIZE="$(awk -v name="$VOLUME" '$1 == name { print $2 }' "$SIZES")"

answer present usedBy "$USERS" size "$SIZE"
