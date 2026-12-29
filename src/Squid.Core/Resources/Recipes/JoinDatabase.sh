# ---- The app's own database ------------------------------------------------------------------------------------------
# The step before this one started it. The app reaches it on the Docker network they share, as every version does from its start, because an app connects when it starts.
DATABASE=""
read_optional_squid_var DATABASE "the kind of database" {{DatabaseB64}}

docker_run_with_database() {
  if [ -n "$DATABASE" ]; then set -- --network "$CONTAINER_NAME" "$@"; fi

  {{RunWithoutDatabase}} "$@"
}

