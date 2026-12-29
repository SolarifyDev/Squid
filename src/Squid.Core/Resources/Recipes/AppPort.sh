
# ---- The port the app is to listen on -----------------------------------------------------------------------------------
# The project's files name PORT, so the app is told the port that is published. A PORT somebody gave the app is theirs, however it is written, and one the image sets is the
# project's: it can be that of a second server behind the published one. Of an app of several parts only the public one has a port.
IMAGE_SETS_PORT={{ImageSetsPort}}

# Asked of the image, because the one it starts from can set PORT too, and as soon as it is built: what is said while a container starts is not in the log.
look_for_port_of_image() {
  local environment

  if ! environment="$(docker image inspect --format '{{range .Config.Env}}{{println (json .)}}{{ end }}' "$1" 2>/dev/null)"; then
    log "Docker did not say whether the image sets PORT, so Squid does not set it."
    return 0
  fi

  case $'\n'"$environment" in
    *$'\n"PORT='*) log "The image sets PORT itself, so Squid does not set it." ;;
    *) IMAGE_SETS_PORT=0 ;;
  esac
}

has_own_port() {
  local name

  case $'\n'"${SQUID_RUN_LINES:-}" in
    *$'\n'[Pp][Oo][Rr][Tt]=*) return 0 ;;
  esac

  for name in ${SQUID_RUN_NAMES[@]+"${SQUID_RUN_NAMES[@]}"}; do
    case "$name" in
      [Pp][Oo][Rr][Tt]) return 0 ;;
    esac
  done

  return 1
}

docker_run_with_port() {
  if [ "${CURRENT_PART:-}" != "${PUBLIC_PART:-}" ] || [ "$IMAGE_SETS_PORT" = "1" ] || has_own_port; then
    {{RunWithoutPort}} "$@"
    return
  fi

  {{RunWithoutPort}} --env "PORT=$CONTAINER_PORT" "$@"
}
