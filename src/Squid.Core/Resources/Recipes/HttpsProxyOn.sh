
# ---- Https for the apps of this server: start the web server ---------------------------------------------------------------
# One container of its own, on ports 80 and 443. It gets no access to Docker, and what steers it answers only inside the container. Before it stays, a certificate of the test service has to
# arrive: that service asks from outside, so it is the proof that names under the domain lead here. Whatever fails, the container goes and both ports are free again.
CERTIFICATE_SECONDS={{CertificateSeconds}}
MEMORY_MEGABYTES={{MemoryMegabytes}}
STARTED=0
GO_BACK_TO=""

read_squid_var DOMAIN "the domain" {{DomainB64}}
read_squid_var IMAGE "the image" {{ImageB64}}
read_squid_var AUTHORITY "the certificate service" {{AuthorityB64}}
read_squid_var TEST_AUTHORITY "the test service" {{TestAuthorityB64}}

CHECK_HOST="squid-check.$DOMAIN"

on_exit() {
  local code=$?
  trap - EXIT

  if [ -n "$GO_BACK_TO" ]; then go_back || true; fi
  if [ "$STARTED" = "1" ]; then docker rm -f "$PROXY" >/dev/null 2>&1 || log "The container '$PROXY' could not be removed; it still holds ports 80 and 443."; fi

  exit "$code"
}

trap on_exit EXIT
trap 'exit 143' TERM
trap 'exit 130' INT

# With this domain, and to the end: the note is the last thing that is written. Then there is nothing to do, and trying again could only take https from the apps.
is_on() {
  is_there container "$PROXY" || return 1

  [ "$(docker inspect --format '{{.State.Running}}' "$PROXY" 2>/dev/null)" = "true" ] && [ "$(docker exec "$PROXY" cat /etc/caddy/squid-domain 2>/dev/null)" = "$DOMAIN" ]
}

# make KIND NAME: the network or volume, unless it is there; then it is ours, see require_ours.
make() {
  if is_there "$1" "$2"; then return 0; fi

  docker "$1" create --label "squid.https=$OWNER" "$2" >/dev/null || refuse unknown "" "Docker did not make the $1 '$2'."
}

refuse_port() {
  local holder
  holder="$(holder_of "$1")"

  refuse port_taken "$1${holder:+ $holder}" "Port $1 is already used${holder:+ by $holder}. Nothing was changed."
}

require_free_ports() {
  local port

  for port in 80 443; do
    if port_answers "$port" || [ -n "$(listeners "$port")" ]; then refuse_port "$port"; fi
  done
}

# write_config AUTHORITY [SITE]: what the web server starts with; the apps have a file each. Only the named service is asked, never another one when it says no.
write_config() {
  printf '{\n\tcert_issuer acme {\n\t\tdir %s\n\t}\n}\n\nimport /etc/caddy/apps/*.caddy\n%s' "$1" "${2:-}"
}

# Runs a command with both volumes and without a network.
with_volumes() { docker run --rm -i --network none -v "$CONFIG:/etc/caddy" -v "$DATA:/data" --entrypoint sh "$IMAGE" -c "$@"; }

# A certificate of an earlier check would answer for this one.
prepare_check() {
  write_config "$TEST_AUTHORITY" "$(printf '\n%s {\n\trespond "squid"\n}\n' "$CHECK_HOST")" |
    with_volumes 'mkdir -p /etc/caddy/apps && rm -f /etc/caddy/squid-domain && rm -rf /data/caddy/certificates/*/"$1" && cat > /etc/caddy/Caddyfile' - "$CHECK_HOST" ||
    refuse unknown "" "The web server's settings could not be written."
}

start_proxy() {
  local error

  STARTED=1
  if error="$(docker run -d --name "$PROXY" --restart unless-stopped --label "squid.https=$OWNER" --network "$NETWORK" --memory "${MEMORY_MEGABYTES}m" --cap-drop ALL --cap-add NET_BIND_SERVICE \
    --security-opt no-new-privileges --log-driver json-file --log-opt max-size=10m --log-opt max-file=3 -p 80:80 -p 443:443 -v "$CONFIG:/etc/caddy" -v "$DATA:/data" "$IMAGE" 2>&1 >/dev/null)"; then return 0; fi

  log "$error" | sed 's/^/  /'

  case "$error" in
    *":80 "*|*":80:"*) case "$error" in *allocated*|*"in use"*|*"not available"*) refuse_port 80 ;; esac ;;
  esac
  case "$error" in *allocated*|*"in use"*|*"not available"*) refuse_port 443 ;; esac

  refuse unknown "" "The web server could not be started."
}

has_certificate() { docker exec "$PROXY" sh -c 'ls /data/caddy/certificates/*/"$1"/"$1".crt' - "$CHECK_HOST" >/dev/null 2>&1; }

wait_for_certificate() {
  local deadline=$((SECONDS + CERTIFICATE_SECONDS))

  log "Asking for a test certificate for $CHECK_HOST."

  while ! has_certificate; do
    if [ "$SECONDS" -ge "$deadline" ]; then explain_no_certificate; fi
    sleep 1
  done
}

explain_no_certificate() {
  local said
  said="$(docker logs --tail 200 "$PROXY" 2>&1 || true)"

  shown docker logs --tail 20 "$PROXY" || true

  case "$(certificate_problem "$said")" in
    limit_reached) refuse limit_reached "" "The certificate service has had too many requests for this domain." ;;
    not_allowed_by_domain) refuse not_allowed_by_domain "" "The domain does not allow this certificate service." ;;
    name_not_found) refuse name_not_found "$CHECK_HOST" "The name $CHECK_HOST does not lead anywhere." ;;
    not_reachable) refuse not_reachable "$CHECK_HOST" "The certificate service did not find this server at $CHECK_HOST." ;;
    *) refuse no_certificate "" "No test certificate arrived within $CERTIFICATE_SECONDS seconds." ;;
  esac
}

# From here on certificates are real, and asked for only when an app has a name.
use_real_service() {
  write_config "$AUTHORITY" | docker exec -i "$PROXY" sh -c 'cat > /etc/caddy/Caddyfile && rm -rf /data/caddy/certificates/*/"$1"' - "$CHECK_HOST" || refuse unknown "" "The web server's settings could not be written."
  shown docker exec "$PROXY" caddy reload --config /etc/caddy/Caddyfile || refuse unknown "" "The web server did not take its settings."

  if [ "$(docker inspect --format '{{.State.Running}}' "$PROXY" 2>/dev/null)" != "true" ]; then refuse unknown "" "The web server stopped."; fi

  printf '%s' "$DOMAIN" | docker exec -i "$PROXY" sh -c 'cat > /etc/caddy/squid-domain' || refuse unknown "" "The web server's settings could not be written."
}

image_of_proxy() { docker inspect --format '{{.Config.Image}}' "$PROXY" 2>/dev/null; }

fetch_image() {
  if docker image inspect "$IMAGE" >/dev/null 2>&1; then return 0; fi

  log "Fetching $IMAGE."
  shown docker pull --quiet "$IMAGE"
}

# ---- A newer one ----
# stays_on CODE DETAIL MESSAGE: the apps have their addresses as before, and why there is no newer web server is said.
stays_on() {
  log "$3 The one that ran goes on."
  answer on code "$1" detail "$2"
  exit 0
}

# It answers its own control interface and has taken the settings.
has_started() {
  local try

  for try in 1 2 3 4 5 6 7 8 9 10; do
    if docker exec "$PROXY" caddy reload --config /etc/caddy/Caddyfile >/dev/null 2>&1; then return 0; fi
    sleep 1
  done

  return 1
}

go_back() {
  IMAGE="$GO_BACK_TO"
  GO_BACK_TO=""
  docker rm -f "$PROXY" >/dev/null 2>&1 || true
  (start_proxy)
}

# Everything it knows is in its volumes, so another container can take over at once, and so can the one before. Names were proven to lead here, so nobody is asked again.
renew_proxy() {
  local before
  before="$(image_of_proxy)" && [ -n "$before" ] || stays_on web_server_not_renewed "" "Docker did not say which web server runs."

  fetch_image || stays_on image_unavailable "$IMAGE" "The image $IMAGE could not be fetched."
  shown with_volumes 'caddy validate --config /etc/caddy/Caddyfile' < /dev/null || stays_on web_server_not_renewed "" "The newer web server does not take the settings."

  log "Changing the web server from $before to $IMAGE."
  GO_BACK_TO="$before"
  remove_proxy

  if (start_proxy) && has_started; then
    GO_BACK_TO=""
    return 0
  fi

  shown docker logs --tail 20 "$PROXY" || true
  go_back || refuse web_server_gone "" "Neither the newer web server nor the one before could be started."
  stays_on web_server_not_renewed "" "The newer web server did not start."
}

require_docker
require_ours

if is_on && [ "$(image_of_proxy)" != "$IMAGE" ]; then
  renew_proxy
  answer on
  exit 0
fi

if is_on; then
  log "The apps of this server get https addresses under $DOMAIN already. Nothing was changed."
  answer on
  exit 0
fi

fetch_image || refuse image_unavailable "$IMAGE" "The image $IMAGE could not be fetched. Nothing was changed."

remove_proxy
require_free_ports
make network "$NETWORK"
make volume "$CONFIG"
make volume "$DATA"
prepare_check
start_proxy
wait_for_certificate
use_real_service

STARTED=0
log "The apps of this server can get https addresses under $DOMAIN."
answer on
