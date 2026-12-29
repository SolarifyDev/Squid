
# ---- Https for the apps of this server: which name leads to which app ---------------------------------------------------------
# Brings the web server in line with the apps Squid knows here, whatever it had before, so it can run at any time and again. Only the container that has an app's exact name and label joins its
# network: never a part of an app that is not public, and never a database. Nothing here starts, stops or changes an app.
REVISION={{Revision}}
APP_COUNT={{AppCount}}
CERTIFICATE_SECONDS={{CertificateSeconds}}
WAIT_SECONDS={{WaitSeconds}}
SITES=/etc/caddy/apps/squid.caddy
APPS=""
WAIT_FOR=""
NEW_SITES=""
JOINED=""
OLD_SITES=""

# ask NAME: the first line an app answers at its name, asked as a visitor would, through the web server and with its certificate.
ASK='nc -w 5 127.0.0.1 443 -e sh -c "exec 3<&0; printf \"GET / HTTP/1.1\r\nHost: \$0\r\nConnection: close\r\n\r\n\" | timeout 10 ssl_client -s 3 -I -n \$0 >&2" "$1" 2>&1 | head -n 1'

read_squid_var DOMAIN "the domain" {{DomainB64}}
# One 'ALIAS CONTAINER NAME' a line.
read_optional_squid_var APPS "the apps" {{AppsB64}}
read_optional_squid_var WAIT_FOR "the name to wait for" {{WaitForB64}}

in_proxy() { docker exec "$PROXY" "$@"; }

# With the image it runs, so that Squid can offer a newer one.
answer_on() { answer on image "$(docker inspect --format '{{.Config.Image}}' "$PROXY" 2>/dev/null || true)"; }

# Only looked at: whoever took the ports keeps them, and starting it again is for a person to say.
require_proxy() {
  local port holder

  if ! is_there container "$PROXY"; then refuse web_server_gone "" "The web server '$PROXY' is not on this server any more."; fi

  if [ "$(docker inspect --format '{{.State.Status}}' "$PROXY" 2>/dev/null)" != "running" ]; then
    for port in 80 443; do
      if port_answers "$port" || [ -n "$(listeners "$port")" ]; then
        holder="$(holder_of "$port")"
        refuse port_taken "$port${holder:+ $holder}" "The web server '$PROXY' does not run, and port $port is used${holder:+ by $holder}."
      fi
    done

    refuse web_server_stopped "" "The web server '$PROXY' does not run on this server."
  fi

  if [ "$(in_proxy cat /etc/caddy/squid-domain 2>/dev/null)" != "$DOMAIN" ]; then refuse unknown "" "The web server is not set up for $DOMAIN."; fi
}

# A list that did not arrive whole must not look like one with fewer apps.
require_whole_list() {
  local count=0 alias rest

  while read -r alias rest; do
    if [ -n "$alias" ]; then count=$((count + 1)); fi
  done <<< "$APPS"

  if [ "$count" -ne "$APP_COUNT" ]; then refuse unknown "" "The list of the apps did not arrive whole: $count of $APP_COUNT. Nothing was changed."; fi
}

read_old_sites() {
  OLD_SITES="$(in_proxy sh -c 'if [ -e "$1" ]; then cat "$1"; fi' - "$SITES")" || refuse unknown "" "The web server's settings could not be read. Nothing was changed."
}

# Two lists can be on their way at once, and the older one can come last.
has_newer() {
  local known

  known="$(printf '%s\n' "$OLD_SITES" | sed -n '1s/^# revision \([0-9][0-9]*\)$/\1/p')"
  [ "${known:-0}" -gt "$REVISION" ]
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

is_taken() { case "$JOINED " in *" $1="*) return 0 ;; esac; return 1; }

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

  # One entry that is not right is no reason to leave the others without their address.
  if ! is_name "$name" || is_taken "$name"; then
    log "'$name' is not a name of its own under $DOMAIN, so it is left out."
    say "$name" failed unknown
    return 0
  fi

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

# What a visitor is shown; Squid reads from it how long it lasts. The first in the file is the name's own.
show_certificate() {
  local certificate

  certificate="$(in_proxy sh -c 'for file in /data/caddy/certificates/*/"$1"/"$1".crt; do sed "/END CERTIFICATE/q" "$file"; break; done' - "$1" 2>/dev/null)" || return 0
  report httpsCertificate name "$1" certificate "$certificate"
}

is_reached() { in_proxy nc -z -w 3 "$1" "$2" >/dev/null 2>&1; }

# tell NAME ALIAS PORT: ready only after the app answered at its name.
tell() {
  local problem

  if has_certificate "$1"; then
    show_certificate "$1"

    case "$(in_proxy sh -c "$ASK" - "$1" 2>/dev/null || true)" in
      # Also what the web server says when it does not reach the app.
      HTTP/*' 502 '*|HTTP/*' 503 '*|HTTP/*' 504 '*) if is_reached "$2" "$3"; then say "$1" ready; else say "$1" failed app_not_there; fi ;;
      HTTP/*) say "$1" ready ;;
      *) if is_reached "$2" "$3"; then say "$1" waiting; else say "$1" failed app_not_there; fi ;;
    esac
    return 0
  fi

  problem="$(certificate_problem "$(docker logs --tail 2000 "$PROXY" 2>&1 | grep -F "\"$1\"" || true)")"
  if [ -n "$problem" ]; then say "$1" failed "$problem"; else say "$1" waiting; fi
}

require_docker
require_ours
require_proxy
require_whole_list
read_old_sites

if has_newer; then
  log "The web server has a newer list of the apps than this one. Nothing was changed."
  answer_on
  exit 0
fi

NEW_SITES="# revision $REVISION"$'\n'

while read -r alias container name; do
  # From nothing: a docker that reads would take the rest of the list.
  if [ -n "$alias" ]; then add_app "$alias" "$container" "$name" < /dev/null; fi
done <<< "$APPS"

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
  # All at once: one that takes its time does not keep the others from being told.
  tell "${app%%=*}" "${target%:*}" "${target##*:}" < /dev/null &
done
wait

answer_on
