
# ---- Back up -----------------------------------------------------------------------------------------------------------
KEEP={{Keep}}

# Only once the new one is good, and never what is more than twice as big as all that came after it: that is the last one from before most of the data went.
remove_old_backups() {
  local all=() size name left biggest=0 index

  while read -r size name; do all+=("$size $name"); done < <(list_backups)

  local remove=()
  left=0

  for ((index = ${#all[@]} - 1; index >= 0; index--)); do
    size="${all[index]%% *}"
    name="${all[index]#* }"

    if [ "$left" -ge "$KEEP" ] && [ "$size" -le $((biggest * 2)) ]; then remove+=("$name"); fi

    left=$((left + 1))
    if [ "$size" -gt "$biggest" ]; then biggest="$size"; fi
  done

  for name in ${remove[@]+"${remove[@]}"}; do in_database rm -f "$BACKUPS/$name" || log "WARNING: the old backup $name could not be removed."; done
}

BEFORE="$(list_backups | tail -n 1)"

write_backup "$FILE" || refuse backup_failed

SIZE="$(list_backups | awk -v name="$FILE" '$2 == name { print $1 }')"
if [ -z "$SIZE" ]; then refuse backup_failed; fi

SMALLER=""
if [ -n "$BEFORE" ] && [ $((SIZE * 2)) -lt "${BEFORE%% *}" ]; then SMALLER=1; fi

remove_old_backups
end done size "$SIZE" smaller "$SMALLER" backups "$(list_backups | awk '{ print $2 }')"
