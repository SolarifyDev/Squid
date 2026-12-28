
# ---- The port the app is to listen on -----------------------------------------------------------------------------------
# The project's files name PORT, so the app is told the port that is published. A PORT somebody gave the app is theirs, however it is written, and of an app of several
# parts only the public one has a port.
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
  if [ "${CURRENT_PART:-}" != "${PUBLIC_PART:-}" ] || has_own_port; then
    {{RunWithoutPort}} "$@"
    return
  fi

  {{RunWithoutPort}} --env "PORT=$CONTAINER_PORT" "$@"
}
