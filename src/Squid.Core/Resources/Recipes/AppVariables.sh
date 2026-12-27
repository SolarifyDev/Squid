
# ---- The app's variables --------------------------------------------------------------------------------------------
# The deployment puts them in a private file beside this script: a name, a space and the value in Base64 on each line. The file is read into memory and removed
# before anything else happens. A value is never an argument of a command (every user of the machine can list those), never in this script's text and never
# printed: docker reads it from a pipe.
VARIABLES_FILE={{VariablesFile}}
SQUID_RUN_LINES=""
SQUID_RUN_NAMES=()
SQUID_RUN_VALUES=()

[ -f "$VARIABLES_FILE" ] || fail "The deployment did not give this script the app's variables."
APP_VARIABLES="$(cat "$VARIABLES_FILE")"
rm -f "$VARIABLES_FILE"

# A list docker reads has one variable a line, each at most 64 KB. A value that does not fit is handed over in the environment of the docker command instead.
fits_a_line() {
  case "$1" in
    *$'\n'*|*$'\r'*) return 1 ;;
  esac

  [ "${#1}" -le 16000 ]
}

# The docker command would take these for itself: where it finds its programs, libraries, settings and certificates, the Docker it talks to, and what bash reserves.
require_harmless_to_docker() {
  local reason="has a value of several lines or a very long one, which only works with"

  case "$1" in
    [!A-Za-z_]*|*[!A-Za-z0-9_]*) fail "The variable '$1' $reason a name of letters, digits and underscores. Rename it." ;;
  esac

  case "$(printf '%s' "$1" | tr '[:lower:]' '[:upper:]')" in
    PATH|HOME|USER|LOGNAME|SHELL|PWD|OLDPWD|TMPDIR|ENV|IFS|PS4|CDPATH|GLOBIGNORE|POSIXLY_CORRECT|UID|EUID|PPID|SHLVL|SHELLOPTS|FUNCNAME|DIRSTACK|GROUPS|RANDOM|SECONDS|LINENO|_|\
    DOCKER_*|BUILDKIT_*|BUILDX_*|LD_*|DYLD_*|BASH*|LC_*|LANG|LANGUAGE|XDG_*|SSL_CERT_*|SSH_AUTH_SOCK|SSH_ASKPASS|SSH_AGENT_PID|GODEBUG|GOTRACEBACK|GOMAXPROCS|GOMEMLIMIT|GOGC|GOROOT|GOCOVERDIR|*_PROXY|SQUID_RUN_*)
      fail "The variable '$1' $reason a name that means nothing to the docker command itself. Rename it, or put its value on one line." ;;
  esac
}

read_app_variables() {
  local name encoded value

  while read -r name encoded; do
    if [ -z "$name" ]; then continue; fi

    value=""
    read_optional_squid_var value "the value of the variable '$name'" "$encoded"

    if fits_a_line "$value"; then
      SQUID_RUN_LINES="${SQUID_RUN_LINES}${name}=${value}"$'\n'
      continue
    fi

    require_harmless_to_docker "$name"

    SQUID_RUN_NAMES+=("$name")
    SQUID_RUN_VALUES+=("$value")
  done <<< "$APP_VARIABLES"

  APP_VARIABLES=""
}

read_app_variables

# docker run with the app's variables. In a subshell, so that nothing exported here reaches another command; its own names are
# ones no variable of the app can have.
docker_run_app() (
  SQUID_RUN_OPTIONS=(--env-file /dev/stdin)

  for SQUID_RUN_I in ${SQUID_RUN_NAMES[@]+"${!SQUID_RUN_NAMES[@]}"}; do
    export "${SQUID_RUN_NAMES[$SQUID_RUN_I]}=${SQUID_RUN_VALUES[$SQUID_RUN_I]}"
    SQUID_RUN_OPTIONS+=(--env "${SQUID_RUN_NAMES[$SQUID_RUN_I]}")
  done

  printf '%s' "$SQUID_RUN_LINES" | docker run "${SQUID_RUN_OPTIONS[@]}" "$@"
)
