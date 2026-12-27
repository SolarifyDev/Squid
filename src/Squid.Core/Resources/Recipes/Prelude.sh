set -euo pipefail

# ---- Prelude: shared by every recipe script ----------------------------------------------------------------------------
# A deployment replaces its variable expressions in the script as plain text, so a value that comes from the deployment (a project or environment
# name inside the extraction path, a release number) must never be written between quotes: a quote in it would end the literal.
# Every such value reaches the script as Base64 (the | ToBase64 filter), a text with no character that means anything to bash,
# and is decoded here into a variable that is only ever used quoted.

log() { printf '%s\n' "$*"; }

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }

# shown COMMAND [ARGUMENT ...]: runs it and shows what it prints, every line indented, and ends as it ended. The server acts on lines that begin with ##squid[, and what a build
# or an app prints is its author's text. A carriage return ends a line for the server too, so what follows one becomes a line of its own here.
shown() {
  local line return=$'\r' next=$'\n  '

  "$@" 2>&1 | while IFS= read -r line || [ -n "$line" ]; do printf '  %s\n' "${line//$return/$next}"; done
}

# report VERB KEY VALUE [KEY VALUE ...]: a line the server reads. Every value is Base64, so nothing in one can end or change the line.
report() {
  local line="##squid[$1"
  shift

  while [ "$#" -ge 2 ]; do
    line="$line $1=\"$(printf '%s' "$2" | base64 | tr -d '\n')\""
    shift 2
  done

  printf '%s]\n' "$line"
}

# fail_because CODE DETAIL MESSAGE [KEY VALUE ...]: fails, and tells the server which of the known reasons it was and what more is known.
fail_because() {
  report publishFailure code "$1" detail "$2" "${@:4}"
  fail "$3"
}

# read_squid_var TARGET LABEL BASE64: decodes into the variable TARGET exactly, trailing newlines included.
read_squid_var() {
  case "$3" in
    ''|*[!A-Za-z0-9+/=]*) fail "The deployment did not give this script $2." ;;
  esac

  local decoded
  decoded="$({ printf '%s' "$3" | { base64 -d 2>/dev/null || base64 -D 2>/dev/null; }; printf x; } || true)"
  printf -v "$1" '%s' "${decoded%x}"
}

# read_optional_squid_var TARGET LABEL BASE64: as read_squid_var; TARGET keeps its value when the deployment has none to give.
read_optional_squid_var() {
  if [ -n "$3" ]; then read_squid_var "$1" "$2" "$3"; fi
}

require_port() {
  case "$2" in
    ''|*[!0-9]*) fail "$1 '$2' is not a TCP port." ;;
  esac

  if [ "$2" -lt 1 ] || [ "$2" -gt 65535 ]; then fail "$1 '$2' is not a TCP port between 1 and 65535."; fi
}

require_number() {
  case "$2" in
    ''|*[!0-9]*) fail "$1 '$2' is not a number." ;;
  esac
}
