
# ---- What Squid's web server on this server is called, and whose it is --------------------------------------------------------
# Everything has a fixed name and a label with the installation of Squid and the number this server has in it. What has the name and not the label is somebody else's, and is never touched.
PROXY=squid-proxy
NETWORK=squid-proxy
CONFIG=squid-proxy-config
DATA=squid-proxy-data

read_squid_var OWNER "the number of the server" {{OwnerB64}}

# answer STATE [KEY VALUE ...]: what the server reads.
answer() { report httpsAnswer state "$@"; }

# refuse CODE DETAIL MESSAGE: ends, and says why.
refuse() {
  answer failed code "$1" detail "$2"
  fail "$3"
}

require_docker() {
  command -v docker >/dev/null 2>&1 || refuse no_docker "" "Docker was not found on this server."
  docker ps -q >/dev/null || refuse no_docker "" "Docker did not answer."
}

# is_there KIND NAME: by its exact name.
is_there() {
  local names

  case "$1" in
    container) names="$(docker ps -a --format '{{.Names}}')" ;;
    *) names="$(docker "$1" ls --format '{{.Name}}')" ;;
  esac || refuse unknown "" "Docker did not say which $1s there are."

  case $'\n'"$names"$'\n' in *$'\n'"$2"$'\n'*) return 0 ;; esac

  return 1
}

# owner_of KIND NAME: empty when it is not there, "?" when it says nothing of an owner.
owner_of() {
  local labels=.Labels owner

  is_there "$1" "$2" || return 0
  if [ "$1" = container ]; then labels=.Config.Labels; fi

  owner="$(docker "$1" inspect --format "{{index $labels \"squid.https\"}}" "$2")" || refuse unknown "" "Docker did not say whose $1 '$2' is."
  printf '%s' "${owner:-?}"
}

require_ours() {
  local thing owner foreign=""

  for thing in "container $PROXY" "network $NETWORK" "volume $CONFIG" "volume $DATA"; do
    owner="$(owner_of ${thing})" || { printf '%s\n' "$owner"; exit 1; }

    if [ -n "$owner" ] && [ "$owner" != "$OWNER" ]; then foreign="$foreign, $thing"; fi
  done

  if [ -n "$foreign" ]; then refuse not_ours "${foreign#, }" "On this server there is already: ${foreign#, }. This Squid did not make it for this server. Nothing was changed."; fi
}

# certificate_problem SAID: which of the known reasons there is no certificate for, in the words of the standard every such service answers with. Nothing when it is none of them.
certificate_problem() {
  case "$1" in
    *acme:error:rateLimited*) printf limit_reached ;;
    *acme:error:caa*) printf not_allowed_by_domain ;;
    *acme:error:dns*) printf name_not_found ;;
    *acme:error:connection*|*acme:error:unauthorized*|*acme:error:tls*) printf not_reachable ;;
  esac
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

remove_proxy() {
  if ! is_there container "$PROXY"; then return 0; fi

  docker rm -f "$PROXY" >/dev/null || refuse unknown "" "Docker did not remove the container '$PROXY'."
}
