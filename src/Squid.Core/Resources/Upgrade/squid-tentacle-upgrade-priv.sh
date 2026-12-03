#!/bin/sh
# squid-tentacle upgrade-priv helper. Installed by install-tentacle.sh (and
# refreshed by the in-UI upgrade), root-owned 0755. The in-UI upgrade runs it
# through sudo as the unprivileged service user, so together with
# package-install it is the ONLY root entry point that user has. Every verb
# takes fixed-shape, strictly validated arguments; nothing here runs
# caller-supplied code or accepts a caller-supplied path outside the shapes
# below.
#
#   upgrade-priv ping
#   upgrade-priv scope-run UNIT SCRIPT     run SCRIPT in a transient scope AS THE CALLER (no escalation)
#   upgrade-priv service stop|start|restart|reset-failed UNIT
#   upgrade-priv service daemon-reload
#   upgrade-priv graceful-dropin UNIT
#   upgrade-priv prepare-log
#   upgrade-priv flat-swap DIR EXTRACT | flat-restore DIR | flat-discard DIR | link-bin DIR
#   upgrade-priv snapshot-apt VERSION | rollback-apt VERSION | snapshot-discard
#   upgrade-priv rollback-pkg dnf|yum VERSION-RELEASE
#
# Exit codes: 64 usage, 65 rejected argument, 66 caller not permitted,
# 9/10/11 flat-swap outcomes (see flat-swap).
set -eu
SAFE_PATH=/usr/sbin:/usr/bin:/sbin:/bin
PATH=$SAFE_PATH
LC_ALL=C
export PATH LC_ALL
umask 022
SNAPSHOT_DIR=/var/lib/squid-tentacle-rollback
LOG_FILE=/var/log/squid-tentacle-upgrade.log
BIN_LINK=/usr/local/bin/squid-tentacle
DROPIN_ROOT=/etc/systemd/system
TMP_ROOT=/tmp
OPT_ROOT=/opt

die() { code=$1; shift; echo "upgrade-priv: $*" >&2; exit "$code"; }
usage() { die 64 "usage: see the header of this helper"; }

# sudo sets SUDO_UID/SUDO_GID itself and a caller cannot override them.
require_caller() {
    CALLER_UID=${SUDO_UID:-}
    CALLER_GID=${SUDO_GID:-}
    case "$CALLER_UID" in ''|*[!0-9]*) die 66 "must be run through sudo by the service user" ;; esac
    case "$CALLER_GID" in ''|*[!0-9]*) die 66 "must be run through sudo by the service user" ;; esac
    [ "$CALLER_UID" != 0 ] || die 66 "refusing to act for root"
}

owned_by_caller() { [ -n "$(find "$1" -maxdepth 0 -user "$CALLER_UID" 2>/dev/null)" ]; }
owned_by_root() { [ -n "$(find "$1" -maxdepth 0 -user 0 2>/dev/null)" ]; }

# Version = the full package version (rpm: VERSION-RELEASE): starts with a
# digit, only [A-Za-z0-9._+~-], so it can never be a second package, a path
# or a package-manager option.
valid_version() {
    case "$1" in ''|[!0-9]*|*[!A-Za-z0-9._+~-]*) return 1 ;; esac
    [ "${#1}" -le 64 ]
}

# squid-tentacle, squid-tentacle-<instance>, optionally with a .service suffix.
valid_unit() {
    base=${1%.service}
    case "$base" in squid-tentacle|squid-tentacle-*) ;; *) return 1 ;; esac
    case "$base" in *[!A-Za-z0-9_@-]*) return 1 ;; esac
    [ "${#1}" -le 64 ]
}

# /opt/<one plain component>. The directory must also be recognisably a
# Tentacle install that the caller already owns (see need_install_dir): the
# caller could already do anything to its content, the helper only performs
# the part that needs the root-owned parent (/opt).
valid_install_path() {
    case "$1" in "$OPT_ROOT"/*) ;; *) return 1 ;; esac
    rest=${1#"$OPT_ROOT"/}
    case "$rest" in ''|.*|*/*|*[!A-Za-z0-9._-]*) return 1 ;; esac
    [ "${#rest}" -le 64 ]
}

plain_dir_owned_by_caller() { [ -d "$1" ] && [ ! -L "$1" ] && owned_by_caller "$1"; }
is_tentacle_tree() { plain_dir_owned_by_caller "$1" && [ -f "$1/Squid.Tentacle" ] && [ ! -L "$1/Squid.Tentacle" ]; }

need_install_dir() {
    valid_install_path "$1" || die 65 "rejected install dir"
    is_tentacle_tree "$1" || die 66 "install dir is not a Tentacle install owned by the caller"
}

need_extract_dir() {
    case "$1" in "$TMP_ROOT"/squid-tentacle-upgrade-*/extract) ;; *) die 65 "rejected extract dir" ;; esac
    case "${1#"$TMP_ROOT"/squid-tentacle-upgrade-}" in */*/*|*..*|*[!A-Za-z0-9/]*) die 65 "rejected extract dir" ;; esac
    is_tentacle_tree "$1" || die 66 "extract dir is not a Tentacle tree owned by the caller"
}

verb_scope_run() {
    [ "$#" -eq 2 ] || usage
    require_caller
    case "$1" in squid-upgrade-[0-9A-Za-z]*) ;; *) die 65 "rejected unit name" ;; esac
    case "$1" in *[!A-Za-z0-9._+~-]*) die 65 "rejected unit name" ;; esac
    [ "${#1}" -le 96 ] || die 65 "rejected unit name"
    case "$2" in "$TMP_ROOT"/squid-upgrade-scoped-*.sh) ;; *) die 65 "rejected script path" ;; esac
    case "${2#"$TMP_ROOT"/squid-upgrade-scoped-}" in */*|*[!0-9.a-z-]*) die 65 "rejected script path" ;; esac
    [ -f "$2" ] && [ ! -L "$2" ] && owned_by_caller "$2" || die 66 "script is not a regular file owned by the caller"
    # The scope runs AS THE CALLER: this verb only detaches the caller's own
    # script from the tentacle cgroup, it never runs anything as root.
    exec systemd-run --scope --collect --quiet "--unit=$1" "--uid=$CALLER_UID" "--gid=$CALLER_GID" /bin/bash "$2"
}

verb_service() {
    [ "$#" -ge 1 ] || usage
    action=$1
    case "$action" in
        daemon-reload)
            [ "$#" -eq 1 ] || usage
            exec systemctl daemon-reload ;;
        stop|start|restart|reset-failed)
            [ "$#" -eq 2 ] || usage
            valid_unit "$2" || die 65 "rejected unit name"
            exec systemctl "$action" "$2" ;;
        *) usage ;;
    esac
}

DROPIN_CONTENT='[Unit]
Wants=network-online.target
After=network-online.target

[Service]
KillMode=mixed
'

verb_graceful_dropin() {
    [ "$#" -eq 1 ] || usage
    valid_unit "$1" || die 65 "rejected unit name"
    unit=${1%.service}
    dir=$DROPIN_ROOT/$unit.service.d
    file=$dir/squid-graceful-stop.conf
    if [ -f "$file" ] && [ ! -L "$file" ] && [ "$(cat "$file")" = "$(printf '%s' "$DROPIN_CONTENT")" ]; then exit 0; fi
    mkdir -p "$dir"
    [ ! -L "$file" ] || rm -f "$file"
    printf '%s' "$DROPIN_CONTENT" > "$file.tmp"
    mv -f "$file.tmp" "$file"
    systemctl daemon-reload
}

verb_prepare_log() {
    [ "$#" -eq 0 ] || usage
    require_caller
    [ ! -L "$LOG_FILE" ] || rm -f "$LOG_FILE"
    : > "$LOG_FILE"
    chown "$CALLER_UID:$CALLER_GID" "$LOG_FILE"
    chmod 0644 "$LOG_FILE"
}

# flat-swap DIR EXTRACT: move DIR aside to DIR.bak and put EXTRACT at DIR.
# Exits: 0 done; 10 backup failed (nothing changed); 11 install failed and
# the previous install was restored; 9 install failed AND restore failed.
verb_flat_swap() {
    [ "$#" -eq 2 ] || usage
    require_caller
    need_install_dir "$1"
    need_extract_dir "$2"
    bak=$1.bak
    if [ -e "$bak" ] || [ -L "$bak" ]; then
        is_tentacle_tree "$bak" || die 66 "stale backup is not a Tentacle tree owned by the caller"
        rm -rf "$bak"
    fi
    mv "$1" "$bak" || exit 10
    if mv "$2" "$1"; then exit 0; fi
    mv "$bak" "$1" || exit 9
    exit 11
}

verb_flat_restore() {
    [ "$#" -eq 1 ] || usage
    require_caller
    valid_install_path "$1" || die 65 "rejected install dir"
    is_tentacle_tree "$1.bak" || die 66 "no restorable backup owned by the caller"
    if [ -e "$1" ] || [ -L "$1" ]; then
        plain_dir_owned_by_caller "$1" || die 66 "install dir is not owned by the caller"
        rm -rf "$1"
    fi
    mv "$1.bak" "$1"
}

verb_flat_discard() {
    [ "$#" -eq 1 ] || usage
    require_caller
    valid_install_path "$1" || die 65 "rejected install dir"
    is_tentacle_tree "$1.bak" || die 66 "no discardable backup owned by the caller"
    rm -rf "$1.bak"
}

verb_link_bin() {
    [ "$#" -eq 1 ] || usage
    require_caller
    need_install_dir "$1"
    [ -e "$1/squid-tentacle" ] || die 66 "install dir has no squid-tentacle entry"
    if [ -e "$BIN_LINK" ] && [ ! -L "$BIN_LINK" ]; then die 66 "$BIN_LINK is not a symlink; leaving it alone"; fi
    ln -sf "$1/squid-tentacle" "$BIN_LINK"
}

# The snapshot directory is root-owned and lives OUTSIDE the service-owned
# state dir: a path component the service user can rename or replace with a
# symlink would let it steer root's writes and the dpkg install below.
ensure_snapshot_dir() {
    [ ! -L "$SNAPSHOT_DIR" ] || die 66 "snapshot dir is a symlink"
    install -d -o 0 -g 0 -m 0755 "$SNAPSHOT_DIR"
    owned_by_root "$SNAPSHOT_DIR" || die 66 "snapshot dir is not root-owned"
}

deb_matches() {
    [ -f "$1" ] && [ ! -L "$1" ] && owned_by_root "$1" || return 1
    [ "$(dpkg-deb -f "$1" Package 2>/dev/null)" = squid-tentacle ] && [ "$(dpkg-deb -f "$1" Version 2>/dev/null)" = "$2" ]
}

# Prints the one snapshot file for version $1, or fails when there is not exactly one.
single_snapshot() {
    found=''
    count=0
    for f in "$SNAPSHOT_DIR"/squid-tentacle_"$1"_*.deb; do
        [ -e "$f" ] || continue
        found=$f
        count=$((count + 1))
    done
    [ "$count" -eq 1 ] || return 1
    printf '%s\n' "$found"
}

# Root fetches the package from the configured, signed Squid repo (apt checks
# the signature chain), records its sha256 and keeps it in a root-owned dir.
verb_snapshot_apt() {
    [ "$#" -eq 1 ] || usage
    valid_version "$1" || die 65 "rejected version"
    ensure_snapshot_dir
    rm -f "$SNAPSHOT_DIR"/squid-tentacle_*.deb "$SNAPSHOT_DIR"/squid-tentacle_*.deb.sha256
    env -i PATH="$SAFE_PATH" apt-get update -qq -o Dir::Etc::sourcelist=sources.list.d/squid.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0 -o Acquire::http::Timeout=60 -o Acquire::Retries=1
    (cd "$SNAPSHOT_DIR" && env -i PATH="$SAFE_PATH" apt-get download -o Acquire::http::Timeout=120 -o Acquire::Retries=1 "squid-tentacle=$1") || die 1 "apt-get download failed"
    file=$(single_snapshot "$1") || die 1 "downloaded snapshot not found"
    deb_matches "$file" "$1" || { rm -f "$file"; die 1 "downloaded package is not squid-tentacle $1"; }
    (cd "$SNAPSHOT_DIR" && sha256sum "$(basename "$file")" > "$(basename "$file").sha256")
    echo "snapshot=$file"
}

verb_rollback_apt() {
    [ "$#" -eq 1 ] || usage
    valid_version "$1" || die 65 "rejected version"
    [ ! -L "$SNAPSHOT_DIR" ] && owned_by_root "$SNAPSHOT_DIR" || die 66 "snapshot dir is not root-owned"
    file=$(single_snapshot "$1") || die 66 "no snapshot for $1"
    deb_matches "$file" "$1" || die 66 "snapshot does not match $1"
    (cd "$SNAPSHOT_DIR" && sha256sum -c "$(basename "$file").sha256" >/dev/null 2>&1) || die 66 "snapshot checksum mismatch"
    exec env -i PATH="$SAFE_PATH" DEBIAN_FRONTEND=noninteractive dpkg -i --force-downgrade "$file"
}

verb_snapshot_discard() {
    [ "$#" -eq 0 ] || usage
    [ -L "$SNAPSHOT_DIR" ] || [ ! -d "$SNAPSHOT_DIR" ] || rm -f "$SNAPSHOT_DIR"/squid-tentacle_*.deb "$SNAPSHOT_DIR"/squid-tentacle_*.deb.sha256
}

verb_rollback_pkg() {
    [ "$#" -eq 2 ] || usage
    case "$1" in dnf|yum) ;; *) usage ;; esac
    valid_version "$2" || die 65 "rejected version"
    exec env -i PATH="$SAFE_PATH" "$1" downgrade -y "squid-tentacle-$2"
}

[ "$#" -ge 1 ] || usage
VERB=$1
shift
case "$VERB" in
    ping) echo "squid-tentacle-upgrade-priv/1" ;;
    scope-run) verb_scope_run "$@" ;;
    service) verb_service "$@" ;;
    graceful-dropin) verb_graceful_dropin "$@" ;;
    prepare-log) verb_prepare_log "$@" ;;
    flat-swap) verb_flat_swap "$@" ;;
    flat-restore) verb_flat_restore "$@" ;;
    flat-discard) verb_flat_discard "$@" ;;
    link-bin) verb_link_bin "$@" ;;
    snapshot-apt) verb_snapshot_apt "$@" ;;
    rollback-apt) verb_rollback_apt "$@" ;;
    snapshot-discard) verb_snapshot_discard "$@" ;;
    rollback-pkg) verb_rollback_pkg "$@" ;;
    *) usage ;;
esac
