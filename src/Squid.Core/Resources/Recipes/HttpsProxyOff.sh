
# ---- Https for the apps of this server: give back ports 80 and 443 ----------------------------------------------------------
# The volumes stay: with the certificates in them, turning it on again asks for no new ones.
require_docker
require_ours
remove_proxy

if is_there network "$NETWORK"; then
  for CONTAINER in $(docker network inspect --format '{{range .Containers}}{{.Name}} {{ end }}' "$NETWORK"); do
    docker network disconnect -f "$NETWORK" "$CONTAINER" || refuse unknown "" "The container '$CONTAINER' could not leave the network '$NETWORK'."
  done

  docker network rm "$NETWORK" >/dev/null || refuse unknown "" "Docker did not remove the network '$NETWORK'."
fi

log "Ports 80 and 443 are free again."
answer off
