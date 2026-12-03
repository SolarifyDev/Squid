#!/bin/sh
# squid-tentacle upgrade-priv helper. Installed by install-tentacle.sh (and
# refreshed by the in-UI upgrade), root-owned 0755. The in-UI upgrade runs it
# through sudo as the unprivileged service user, so together with
# package-install it is the ONLY root entry point that user has. Every verb
# takes fixed-shape, strictly validated arguments; nothing here runs
# caller-supplied code or accepts a caller-supplied path outside the shapes
# below.
#
#   upgrade-priv ping                      prints squid-tentacle-upgrade-priv/N; N >= 2 has the package-install verb
#   upgrade-priv package-install apt|dnf|yum VERSION   install the squid-tentacle package of exactly that version
#   upgrade-priv scope-run UNIT SCRIPT     run SCRIPT in a transient scope AS THE CALLER (no escalation)
#   upgrade-priv service stop|start|restart|reset-failed UNIT
#   upgrade-priv service daemon-reload
#   upgrade-priv graceful-dropin UNIT
#   upgrade-priv prepare-log
#   upgrade-priv flat-begin DIR | flat-install-release DIR VERSION | flat-restore DIR | flat-discard DIR | link-bin DIR
#   upgrade-priv snapshot-apt VERSION | rollback-apt VERSION | snapshot-discard
#   upgrade-priv rollback-pkg dnf|yum VERSION-RELEASE
#
# Exit codes: 64 usage, 65 rejected argument, 66 caller not permitted, 69 required tool missing,
# 2/3/7/9/10/11 flat install outcomes (see flat-begin / flat-install-release).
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
WORK_ROOT=/var/lib/squid-tentacle-work
ETC_DIR=/etc/squid-tentacle
CONF_DIR=/etc/squid-tentacle-upgrade
PROXY_ENV_FILE=/etc/environment
ROOT_UID=0
DEFAULT_RELEASE_BASE=https://github.com/SolarifyDev/Squid/releases/download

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

# Numeric owner of a path, from ls (portable: no dependency on find, whose user matching differs between
# findutils releases). Empty when the path does not exist.
owner_uid() {
    set -- $(ls -ldn -- "$1" 2>/dev/null)
    printf '%s' "${3:-}"
}

owned_by_caller() { [ "$(owner_uid "$1")" = "$CALLER_UID" ]; }
owned_by_root() { [ "$(owner_uid "$1")" = 0 ]; }

# setpriv (util-linux 2.24+, on every supported distro including RHEL 8) is how the scope drops to the caller.
# systemd-run --scope --uid/--gid does NOT reset the supplementary groups on systemd 239-252 (RHEL 8/9, Ubuntu
# 20.04/22.04, Debian 12): the script would keep sudo's root groups (gid 0) and could read root-group files.
have_setpriv() { command -v setpriv >/dev/null 2>&1; }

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

# A tree root already owns (a package-managed install) is as trustworthy as one the caller owns for the
# purposes of moving it aside or putting it back: the caller gains nothing it did not already have.
owned_by_caller_or_root() { owned_by_caller "$1" || owned_by_root "$1"; }
is_trusted_tree() { [ -d "$1" ] && [ ! -L "$1" ] && owned_by_caller_or_root "$1" && [ -f "$1/Squid.Tentacle" ] && [ ! -L "$1/Squid.Tentacle" ]; }

need_install_dir() {
    valid_install_path "$1" || die 65 "rejected install dir"
    is_tentacle_tree "$1" || die 66 "install dir is not a Tentacle install owned by the caller"
}

verb_scope_run() {
    [ "$#" -eq 2 ] || usage
    require_caller
    case "$1" in squid-upgrade-[0-9A-Za-z]*) ;; *) die 65 "rejected unit name" ;; esac
    case "$1" in *[!A-Za-z0-9._+~-]*) die 65 "rejected unit name" ;; esac
    [ "${#1}" -le 96 ] || die 65 "rejected unit name"
    case "$2" in "$TMP_ROOT"/squid-upgrade-scoped-*.sh) ;; *) die 65 "rejected script path" ;; esac
    case "${2#"$TMP_ROOT"/squid-upgrade-scoped-}" in */*|*[!0-9.a-z-]*) die 65 "rejected script path" ;; esac
    [ -f "$2" ] || die 66 "script does not exist or is not a regular file: $2"
    [ ! -L "$2" ] || die 66 "script is a symlink: $2"
    owned_by_caller "$2" || die 66 "script is owned by uid '$(owner_uid "$2")', not the caller ($CALLER_UID): $2"
    # The scope runs AS THE CALLER: this verb only detaches the caller's own
    # script from the tentacle cgroup, it never runs anything as root. setpriv
    # drops uid, gid AND the supplementary groups inside the scope. If it is
    # missing or the drop fails the command fails: nothing falls back to root
    # or to root's groups.
    have_setpriv || die 69 "setpriv (util-linux) is required to drop the caller's supplementary groups inside the scope and was not found; this host must keep the legacy sudoers layout"
    exec systemd-run --scope --collect --quiet "--unit=$1" "$(command -v setpriv)" "--reuid=$CALLER_UID" "--regid=$CALLER_GID" --clear-groups /bin/bash "$2"
}

# package-install apt|dnf|yum VERSION: the ONLY package-manager entry point of the helper layout (there is deliberately no
# separately granted package-install helper: an older Squid server that only knows that helper must fail BEFORE it changes
# anything on disk). VERSION is the full package version (rpm: VERSION-RELEASE); valid_version admits only
# [A-Za-z0-9._+~-] starting with a digit, so it can never smuggle in a second package, a local .deb/.rpm path or a
# package-manager option. The commands are byte-for-byte the standalone package-install helper's (pinned by tests).
verb_package_install() {
    [ "$#" -eq 2 ] || usage
    valid_version "$2" || die 65 "rejected version"
    case "$1" in
        apt)
            env -i PATH="$SAFE_PATH" apt-get update -qq -o Dir::Etc::sourcelist=sources.list.d/squid.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0 -o Acquire::http::Timeout=60 -o Acquire::Retries=1
            exec env -i PATH="$SAFE_PATH" DEBIAN_FRONTEND=noninteractive apt-get install -y --allow-downgrades -o Acquire::http::Timeout=120 -o Acquire::Retries=1 "squid-tentacle=$2"
            ;;
        dnf|yum)
            exec env -i PATH="$SAFE_PATH" "$1" install -y "squid-tentacle-$2"
            ;;
        *) usage ;;
    esac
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

# flat-begin DIR: for an install dir the CALLER owns (the standard layout). Only the part that needs the
# root-owned parent (/opt) happens here: DIR moves aside to DIR.bak and an empty caller-owned DIR takes its
# place; the caller then fills it with its own extract. No caller-supplied path (so no dependence on the
# caller's TMPDIR) and no caller bytes ever land in a root-owned dir.
# Exits: 0 done; 10 nothing changed; 9 could not even put the old install back.
verb_flat_begin() {
    [ "$#" -eq 1 ] || usage
    require_caller
    need_install_dir "$1"
    bak=$1.bak
    if [ -e "$bak" ] || [ -L "$bak" ]; then
        is_trusted_tree "$bak" || die 66 "stale backup is not a Tentacle tree owned by the caller or root"
        rm -rf "$bak"
    fi
    mv "$1" "$bak" || exit 10
    if mkdir "$1" && chown "$CALLER_UID:$CALLER_GID" "$1" && chmod 0755 "$1"; then exit 0; fi
    rm -rf "$1"
    mv "$bak" "$1" || exit 9
    exit 10
}

# A directory only root can change: a real directory owned by root that neither group nor others may write. Nothing the
# service user does can add, remove or swap a file in it (unlike /etc/squid-tentacle, which the service user owns).
root_only_dir() {
    [ -d "$1" ] && [ ! -L "$1" ] && owned_by_root "$1" || return 1
    set -- $(ls -ldn -- "$1" 2>/dev/null)
    case "${1:-}" in d????-??-?*) return 0 ;; *) return 1 ;; esac
}

# The first 4 KiB of a regular file that root owns, read through ONE open file descriptor: what is checked is exactly what
# is read, whatever the path is swapped for in between (no check-then-read gap). Prints nothing and fails when the file is
# absent, a symlink, not regular or not owned by root.
read_root_owned_file() {
    [ -f "$1" ] && [ ! -L "$1" ] || return 1
    (
        exec 3< "$1" || exit 1
        set -- $(ls -ldnL -- /dev/fd/3 2>/dev/null)
        case "${1:-}" in -*) ;; *) exit 1 ;; esac
        [ "${3:-}" = "$ROOT_UID" ] || exit 1
        head -c 4096 <&3
    )
}

# The root-only config directory the in-UI refresh writes (a mirror, the Tentacle's proxy). When it exists it MUST be root-only:
# a directory the service user could write would let it feed root's download.
require_root_only_conf_dir() {
    root_only_dir "$CONF_DIR" || die 66 "$CONF_DIR is not a root-only directory (owned by root, not writable by group or others)"
}

export_proxy_lines() {
    while IFS='=' read -r key value; do
        case "$key" in http_proxy|https_proxy|HTTP_PROXY|HTTPS_PROXY|no_proxy|NO_PROXY|all_proxy|ALL_PROXY) ;; *) continue ;; esac
        value=${value#\"}; value=${value%\"}; value=${value#\'}; value=${value%\'}
        case "$value" in ''|*[!A-Za-z0-9._:/@,%-]*) continue ;; esac
        export "$key=$value"
    done
}

proxy_from_system() {
    [ -f "$PROXY_ENV_FILE" ] || return 0
    export_proxy_lines < "$PROXY_ENV_FILE"
}

# The proxy of the Tentacle's own unit, persisted by the root-run refresh (see upgrade-linux-tentacle.sh): wins over /etc/environment.
proxy_from_conf() {
    [ -d "$CONF_DIR" ] || return 0
    require_root_only_conf_dir
    content=$(read_root_owned_file "$CONF_DIR/proxy.env" || true)
    [ -n "$content" ] || return 0
    export_proxy_lines <<PROXY_EOF
$content
PROXY_EOF
}

# First line of the named config file: the root-only config dir first, then the pre-existing location in /etc/squid-tentacle
# (a directory the service user owns: only a file that root owns is honoured, and it is read through one descriptor).
conf_first_line() {
    line=''
    if [ -d "$CONF_DIR" ]; then
        require_root_only_conf_dir
        line=$(read_root_owned_file "$CONF_DIR/$1" | head -n 1 || true)
    fi
    [ -n "$line" ] || line=$(read_root_owned_file "$ETC_DIR/$1" | head -n 1 || true)
    printf '%s\n' "$line"
}

release_base_url() {
    base=$DEFAULT_RELEASE_BASE
    line=$(conf_first_line download-base-url)
    if [ -n "$line" ]; then
        case "$line" in https://*|http://*) ;; *) die 65 "rejected download-base-url" ;; esac
        case "$line" in *[!A-Za-z0-9._:/-]*) die 65 "rejected download-base-url" ;; esac
        base=${line%/}
    fi
    printf '%s\n' "$base"
}

# flat-install-release DIR VERSION: for a ROOT-owned install dir (apt/rpm-managed host falling back to a
# tarball upgrade). Root itself downloads the exact release tarball for the validated VERSION from the same
# release URL the upgrade script uses (a mirror's base URL comes from the root-only /etc/squid-tentacle-upgrade/download-base-url
# the in-UI refresh wrote, else a root-owned /etc/squid-tentacle/download-base-url; the Tentacle's proxy from
# /etc/squid-tentacle-upgrade/proxy.env, else /etc/environment), verifies the published .sha256 companion,
# extracts into a root-owned work dir and swaps. The service user supplies a version string, never bytes.
# Checksum policy is exactly the script's today: a published companion that parses MUST match (exit 7); when
# none is published the download is accepted with a warning.
# Exits: 0 done; 2 download failed; 3 bad archive; 7 checksum mismatch; 9 swap failed AND restore failed;
# 10 nothing changed; 11 swap failed and the previous install was restored. The old install is untouched on 2/3/7/10.
cleanup_work() { rm -rf "$work"; }

verb_flat_install_release() {
    [ "$#" -eq 2 ] || usage
    require_caller
    valid_install_path "$1" || die 65 "rejected install dir"
    valid_version "$2" || die 65 "rejected version"
    [ -d "$1" ] && [ ! -L "$1" ] && owned_by_root "$1" && [ -f "$1/Squid.Tentacle" ] || die 66 "install dir is not a root-owned Tentacle install (use flat-begin)"
    case "$(uname -m)" in
        x86_64) rid=linux-x64 ;;
        aarch64|arm64) rid=linux-arm64 ;;
        *) die 2 "unsupported architecture" ;;
    esac
    proxy_from_system
    proxy_from_conf
    url="$(release_base_url)/$2/squid-tentacle-$2-$rid.tar.gz"
    [ ! -L "$WORK_ROOT" ] || die 66 "work root is a symlink"
    install -d -o 0 -g 0 -m 0700 "$WORK_ROOT"
    owned_by_root "$WORK_ROOT" || die 66 "work root is not root-owned"
    work=$(mktemp -d "$WORK_ROOT/release.XXXXXX") || die 10 "cannot create a work dir"
    trap cleanup_work EXIT
    echo "upgrade-priv: downloading $url" >&2
    curl -fsSL --connect-timeout 15 --max-time 300 --retry 3 --retry-delay 5 -o "$work/archive.tar.gz" "$url" || die 2 "download failed: $url (the existing install is untouched; for a mirror put its base URL in $CONF_DIR/download-base-url, as root)"
    expected=$(curl -fsSL --max-time 10 "$url.sha256" 2>/dev/null | awk '{print $1}' | tr -d '[:space:]' || true)
    case "$expected" in *[!0-9a-fA-F]*) expected='' ;; esac
    [ "${#expected}" -eq 64 ] || expected=''
    if [ -n "$expected" ]; then
        actual=$(sha256sum "$work/archive.tar.gz" | awk '{print $1}')
        [ "$(printf '%s' "$actual" | tr 'A-F' 'a-f')" = "$(printf '%s' "$expected" | tr 'A-F' 'a-f')" ] || die 7 "SHA256 mismatch (expected $expected, got $actual); the existing install is untouched"
    else
        echo "upgrade-priv: warning: no valid $url.sha256 published; accepting the download unverified (same as the tarball upgrade)" >&2
    fi
    mkdir "$work/extract"
    tar xzf "$work/archive.tar.gz" -C "$work/extract" --no-same-owner || die 3 "cannot extract the archive; the existing install is untouched"
    [ -f "$work/extract/Squid.Tentacle" ] && [ ! -L "$work/extract/Squid.Tentacle" ] || die 3 "archive has no Squid.Tentacle; the existing install is untouched"
    chmod 0755 "$work/extract/Squid.Tentacle"
    ln -sf Squid.Tentacle "$work/extract/squid-tentacle"
    bak=$1.bak
    if [ -e "$bak" ] || [ -L "$bak" ]; then
        is_trusted_tree "$bak" || die 66 "stale backup is not a Tentacle tree owned by the caller or root"
        rm -rf "$bak"
    fi
    mv "$1" "$bak" || exit 10
    if mv "$work/extract" "$1"; then exit 0; fi
    mv "$bak" "$1" || exit 9
    exit 11
}

verb_flat_restore() {
    [ "$#" -eq 1 ] || usage
    require_caller
    valid_install_path "$1" || die 65 "rejected install dir"
    is_trusted_tree "$1.bak" || die 66 "no restorable backup owned by the caller or root"
    if [ -e "$1" ] || [ -L "$1" ]; then
        [ -d "$1" ] && [ ! -L "$1" ] && owned_by_caller_or_root "$1" || die 66 "install dir is not owned by the caller or root"
        rm -rf "$1"
    fi
    mv "$1.bak" "$1"
}

verb_flat_discard() {
    [ "$#" -eq 1 ] || usage
    require_caller
    valid_install_path "$1" || die 65 "rejected install dir"
    is_trusted_tree "$1.bak" || die 66 "no discardable backup owned by the caller or root"
    rm -rf "$1.bak"
}

verb_link_bin() {
    [ "$#" -eq 1 ] || usage
    require_caller
    valid_install_path "$1" || die 65 "rejected install dir"
    is_trusted_tree "$1" || die 66 "install dir is not a Tentacle install owned by the caller or root"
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
    ping) echo "squid-tentacle-upgrade-priv/2" ;;
    package-install) verb_package_install "$@" ;;
    scope-run) verb_scope_run "$@" ;;
    service) verb_service "$@" ;;
    graceful-dropin) verb_graceful_dropin "$@" ;;
    prepare-log) verb_prepare_log "$@" ;;
    flat-begin) verb_flat_begin "$@" ;;
    flat-install-release) verb_flat_install_release "$@" ;;
    flat-restore) verb_flat_restore "$@" ;;
    flat-discard) verb_flat_discard "$@" ;;
    link-bin) verb_link_bin "$@" ;;
    snapshot-apt) verb_snapshot_apt "$@" ;;
    rollback-apt) verb_rollback_apt "$@" ;;
    snapshot-discard) verb_snapshot_discard "$@" ;;
    rollback-pkg) verb_rollback_pkg "$@" ;;
    *) usage ;;
esac
