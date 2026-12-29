
# ---- Https for the apps of this server: which name leads to which app ---------------------------------------------------------
# Brings the web server in line with the apps Squid knows here, whatever it had before, so it can run at any time and again. Only the container that has an app's exact name and label joins its
# network: never a part of an app that is not public, and never a database. Nothing here starts, stops or changes an app.
CERTIFICATE_SECONDS={{CertificateSeconds}}
WAIT_SECONDS={{WaitSeconds}}
SITES=/etc/caddy/apps/squid.caddy
APPS=""
WAIT_FOR=""
NEW_SITES=""
JOINED=""

read_squid_var DOMAIN "the domain" {{DomainB64}}
# One 'ALIAS CONTAINER NAME' a line.
read_optional_squid_var APPS "the apps" {{AppsB64}}
read_optional_squid_var WAIT_FOR "the name to wait for" {{WaitForB64}}

in_proxy() { docker exec "$PROXY" "$@"; }

require_proxy() {
  if ! is_there container "$PROXY" || [ "$(docker inspect --format '{{.State.Running}}' "$PROXY" 2>/dev/null)" != "true" ]; then refuse unknown "" "The web server '$PROXY' does not run on this server."; fi
  if [ "$(in_proxy cat /etc/caddy/squid-domain 2>/dev/null)" != "$DOMAIN" ]; then refuse unknown "" "The web server is not set up for $DOMAIN."; fi
}

# say NAME STATE [CODE]: how it is with one app.
say() { report httpsApp name "$1" state "$2" code "${3:-}"; }

label_of() { docker container inspect --format '{{index .Config.Labels "squid.app"}}' "$1" 2>/dev/null || true; }

is_app() { is_there container "$1" && [ "$(label_of "$1")" = "$1" ]; }

# One label under the domain. It becomes part of the web server's settings.
is_name() {
  local label="${1%".$DOMAIN"}"

  [ "$label" != "$1" ] && [ "${#label}" -le 63 ] || return 1

  case "$label" in
    ''|-*|*-|*[!a-z0-9-]*) return 1 ;;
  esac
}

# The one port of the container that is published on this server.
port_of() {
  local ports

  ports="$(docker container inspect --format '{{range $port, $_ := .HostConfig.PortBindings}}{{$port}} {{ end }}' "$1" 2>/dev/null || true)"
  ports="${ports% }"

  case "${ports%/tcp}" in
    ''|*[!0-9]*) return 1 ;;
  esac

  printf '%s' "${ports%/tcp}"
}

# join CONTAINER ALIAS: a container's own name can be longer than a name on a network may be.
join() {
  local aliases

  aliases="$(docker container inspect --format '{{with index .NetworkSettings.Networks "squid-proxy"}}joined {{range .Aliases}}{{.}} {{ end }}{{ end }}' "$1" 2>/dev/null)" || return 1

  case "$aliases" in
    *" $2 "*) return 0 ;;
    joined*) docker network disconnect "$NETWORK" "$1" || return 1 ;;
  esac

  docker network connect --alias "$2" "$NETWORK" "$1"
}

add_app() {
  local alias="$1" container="$2" name="$3" port

  if ! is_name "$name"; then refuse unknown "" "'$name' is not a name under $DOMAIN."; fi

  if ! is_app "$container" || ! port="$(port_of "$container")" || ! shown join "$container" "$alias"; then
    log "The app '$container' is not on this server as it should be, so $name leads nowhere."
    say "$name" failed app_not_there
    return 0
  fi

  JOINED="$JOINED $name=$alias:$port"
  # While a new version takes over, visitors wait instead of seeing an error.
  NEW_SITES="$NEW_SITES$(printf '# %s\n%s {\n\treverse_proxy %s:%s {\n\t\tlb_try_duration %ss\n\t}\n}' "$container" "$name" "$alias" "$port" "$WAIT_SECONDS")"$'\n'
}

# When the web server refuses the new names it goes on with those it has, and the file says so too.
write_sites() {
  printf '%s' "$NEW_SITES" | docker exec -i "$PROXY" sh -c 'mkdir -p /etc/caddy/apps && rm -f "$1.before" && { [ ! -f "$1" ] || cp "$1" "$1.before"; } && cat > "$1.new" && mv "$1.new" "$1"' - "$SITES" || refuse unknown "" "The web server's settings could not be written."

  if shown in_proxy caddy reload --config /etc/caddy/Caddyfile; then return 0; fi

  in_proxy sh -c 'if [ -f "$1.before" ]; then mv "$1.before" "$1"; else rm -f "$1"; fi' - "$SITES" || true
  refuse unknown "" "The web server did not take its settings; it goes on with those it had."
}

# Those that had a name before and have none now.
let_go() {
  local container

  for container in $(printf '%s\n' "$1" | sed -n 's/^# \([a-z0-9-]*\)$/\1/p'); do
    case $'\n'"$NEW_SITES" in *$'\n'"# $container"$'\n'*) continue ;; esac

    if is_app "$container"; then docker network disconnect "$NETWORK" "$container" >/dev/null 2>&1 || true; fi
  done
}

has_certificate() { in_proxy sh -c 'ls /data/caddy/certificates/*/"$1"/"$1".crt' - "$1" >/dev/null 2>&1; }

# tell NAME ALIAS PORT
tell() {
  local problem

  if has_certificate "$1"; then
    if in_proxy nc -z -w 3 "$2" "$3" >/dev/null 2>&1; then say "$1" ready; else say "$1" failed app_not_there; fi
    return 0
  fi

  problem="$(certificate_problem "$(docker logs --tail 2000 "$PROXY" 2>&1 | grep -F "\"$1\"" || true)")"
  if [ -n "$problem" ]; then say "$1" failed "$problem"; else say "$1" waiting; fi
}

require_docker
require_ours
require_proxy

while read -r alias container name; do
  # From nothing: a docker that reads would take the rest of the list.
  if [ -n "$alias" ]; then add_app "$alias" "$container" "$name" < /dev/null; fi
done <<< "$APPS"

OLD_SITES="$(in_proxy cat "$SITES" 2>/dev/null || true)"
write_sites
let_go "$OLD_SITES"

case "$JOINED " in
  *" $WAIT_FOR="*)
    log "Waiting for the certificate of $WAIT_FOR."
    deadline=$((SECONDS + CERTIFICATE_SECONDS))
    while ! has_certificate "$WAIT_FOR" && [ "$SECONDS" -lt "$deadline" ]; do sleep 1; done
    ;;
esac

for app in $JOINED; do
  target="${app#*=}"
  tell "${app%%=*}" "${target%:*}" "${target##*:}"
done

answer on
