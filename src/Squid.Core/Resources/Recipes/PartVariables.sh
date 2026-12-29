
# ---- The variables of one part ---------------------------------------------------------------------------------------
# Every part gets the app's variables and its own, and nothing of another part's. Its own value wins. The server ignores the case of a variable's name, and so the case of
# the part in it; two names that differ only in case are one variable here as well.
load_variables_of() {
  local name encoded own="" shared="" own_names=" "

  shopt -s nocasematch

  while read -r name encoded; do
    case "Squid.Publish.$name" in
      "Squid.Publish.PartEnv.$1."?*)
        name="${name#*.}"
        name="${name#*.}"
        own="${own}${name} ${encoded}"$'\n'
        own_names="${own_names}${name} "
        ;;
      "Squid.Publish.Env."?*) shared="${shared}${name#*.} ${encoded}"$'\n' ;;
    esac
  done <<< "$ALL_VARIABLES"

  while read -r name encoded; do
    if [ -z "$name" ] || [[ "$own_names" == *" $name "* ]]; then continue; fi

    own="${own}${name} ${encoded}"$'\n'
  done <<< "$shared"

  shopt -u nocasematch

  SQUID_RUN_LINES=""
  SQUID_RUN_NAMES=()
  SQUID_RUN_VALUES=()
  APP_VARIABLES="$own"
  read_app_variables
}
