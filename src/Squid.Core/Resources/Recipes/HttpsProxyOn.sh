
# ---- Https for the apps of this server: start the web server ---------------------------------------------------------------
# One container of its own, on ports 80 and 443. It gets no access to Docker, and what steers it answers only inside the container. Before it stays, a certificate of the test service has to
# arrive: that service asks from outside, so it is the proof that names under the domain lead here. Whatever fails, the container goes and both ports are free again.
CERTIFICATE_SECONDS={{CertificateSeconds}}
MEMORY_MEGABYTES={{MemoryMegabytes}}
STARTED=0

read_squid_var DOMAIN "the domain" {{DomainB64}}
read_squid_var IMAGE "the image" {{ImageB64}}
read_squid_var AUTHORITY "the certificate service" {{AuthorityB64}}
read_squid_var TEST_AUTHORITY "the test service" {{TestAuthorityB64}}

CHECK_HOST="squid-check.$DOMAIN"

on_exit() {
  local code=$?
  trap - EXIT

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

port_answers() { (exec 3<>"/dev/tcp/127.0.0.1/$1") >/dev/null 2>&1; }

listeners() { if command -v ss >/dev/null 2>&1; then ss -Hltnp "sport = :$1" 2>/dev/null || true; fi; }

# Who has the port, as far as it can be told: a container by its name, a program by its own.
holder_of() {
  local name

  name="$(docker ps --filter "publish=$1" --format '{{.Names}}' 2>/dev/null | head -n 1 || true)"
  if [ -z "$name" ]; then name="$(listeners "$1" | sed -n 's/.*users:(("\([^"]*\)".*/\1/p' | head -n 1)"; fi

  printf '%s' "$name" | tr -cd 'A-Za-z0-9._ -'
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

# In the words of the standard every such service answers with.
explain_no_certificate() {
  local said
  said="$(docker logs --tail 200 "$PROXY" 2>&1 || true)"

  shown docker logs --tail 20 "$PROXY" || true

  case "$said" in
    *acme:error:rateLimited*) refuse limit_reached "" "The certificate service has had too many requests for this domain." ;;
    *acme:error:caa*) refuse not_allowed_by_domain "" "The domain does not allow this certificate service." ;;
    *acme:error:dns*) refuse name_not_found "$CHECK_HOST" "The name $CHECK_HOST does not lead anywhere." ;;
    *acme:error:connection*|*acme:error:unauthorized*|*acme:error:tls*) refuse not_reachable "$CHECK_HOST" "The certificate service did not find this server at $CHECK_HOST." ;;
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

require_docker
require_ours

if is_on; then
  log "The apps of this server get https addresses under $DOMAIN already. Nothing was changed."
  answer on
  exit 0
fi

if ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
  log "Fetching $IMAGE."
  shown docker pull --quiet "$IMAGE" || refuse image_unavailable "$IMAGE" "The image $IMAGE could not be fetched. Nothing was changed."
fi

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
