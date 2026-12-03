#!/bin/bash
# Runs as root inside a throwaway container (see SudoersCompatibilityE2ETests).
# Feeds the REAL installer's sudoers + helper block to the container's REAL
# sudo, then runs the REAL server-rendered apt/yum snippets as the service user.
# Package managers and systemd-run are root-owned argv-recording stubs, so the
# test proves what sudo lets through without touching any package repo.
#
#   $1 = sudo flavour: default | ws (classic sudo.ws on sudo-rs hosts) | cargo (sudo-rs on classic hosts)
#
# /seam-in (read-only mount) holds install-tentacle.sh, upgrade-linux-tentacle.sh,
# apt-snippet.sh, yum-snippet.sh; they are copied to /seam so the service user
# can read them. Every result is printed as "RESULT key=value".
set -u

mkdir -p /seam && cp /seam-in/* /seam/ && chmod 755 /seam && chmod 644 /seam/*

FLAVOUR="${1:-default}"
SEAM_BIN=/opt/seam-bin
mkdir -p "$SEAM_BIN"
case "$FLAVOUR" in
    ws)    ln -sf /usr/bin/sudo.ws "$SEAM_BIN/sudo"; ln -sf /usr/sbin/visudo.ws "$SEAM_BIN/visudo" ;;
    cargo) ln -sf /usr/lib/cargo/bin/sudo "$SEAM_BIN/sudo"; ln -sf /usr/lib/cargo/bin/visudo "$SEAM_BIN/visudo" ;;
esac
SEAM_PATH="$SEAM_BIN:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"
export PATH="$SEAM_PATH"

USER_NAME=squid-tentacle
STATE=/var/lib/squid-tentacle
HELPER=/usr/libexec/squid-tentacle/package-install
PRIV=/usr/libexec/squid-tentacle/upgrade-priv
STUB_LOG=/tmp/pkg-stub.log

result() { echo "RESULT $1=$2"; }

result sudo_version "$(sudo -V 2>/dev/null | head -1)"

# ── Host shaped like install-tentacle.sh leaves it ──────────────────────────
useradd -r -M -s /sbin/nologin "$USER_NAME" 2>/dev/null || useradd -r -M "$USER_NAME"
mkdir -p "$STATE/rollback"
chown -R "$USER_NAME:$USER_NAME" "$STATE"
mkdir -p /etc/apt/sources.list.d /etc/yum.repos.d /etc/sudoers.d
touch /etc/apt/sources.list.d/squid.list /etc/yum.repos.d/squid-tentacle.repo

: > "$STUB_LOG"; chmod 666 "$STUB_LOG"
for bin in apt-get dnf yum systemd-run; do
    rm -f "/usr/bin/$bin"
    printf '#!/bin/sh\nprintf "%%s" "%s" >> %s\nfor a in "$@"; do printf "[%%s]" "$a" >> %s; done\necho >> %s\n' \
        "$bin" "$STUB_LOG" "$STUB_LOG" "$STUB_LOG" > "/usr/bin/$bin"
    chmod 755 "/usr/bin/$bin"
done

# ── Producer: the installer's stale rollback-dir handling (a separate section of the installer) ──────
# A service-owned rollback dir left by an older installer feeds a root dpkg: the helper layout must remove it.
sed -n '/^# -- rollback dir layout/,/^# -- end rollback dir layout/p' /seam/install-tentacle.sh > /tmp/rollback-frag.sh
PRIVILEGE_LAYOUT=helper STATE_DIR="$STATE" bash -eu /tmp/rollback-frag.sh

# ── Producer: the installer's real sudoers + helper block ───────────────────
sed -n '/^# -- Sudoers rule for the upgrade flow/,/^# Verify binary is runnable/p' /seam/install-tentacle.sh > /tmp/install-block.sh
INSTALL_OUT=$(PRIVILEGE_LAYOUT=helper SERVICE_USER="$USER_NAME" STATE_DIR="$STATE" bash -euo pipefail /tmp/install-block.sh 2>&1)
INSTALL_RC=$?
echo "$INSTALL_OUT" | sed 's/^/[installer] /'
result installer_rc "$INSTALL_RC"
result installed_sudoers "$(echo "$INSTALL_OUT" | grep -c '^Installed upgrade sudoers rule: ')"
result helper_present "$([ -e "$HELPER" ] && echo 1 || echo 0)"
result priv_stat "$(stat -c '%U:%G:%a' "$PRIV" 2>/dev/null)"
result helper_dir_stat "$(stat -c '%U:%G:%a' "$(dirname "$HELPER")" 2>/dev/null)"
result installer_warned_helper "$(echo "$INSTALL_OUT" | grep -c "does not grant '$HELPER")"
result installer_warned_priv "$(echo "$INSTALL_OUT" | grep -c "does not grant '$PRIV")"
result stale_rollback_removed "$([ -d "$STATE/rollback" ] && echo 0 || echo 1)"
result sudoers_has_wildcard "$(grep -v '^#' /etc/sudoers.d/squid-tentacle-upgrade | grep -c '\*')"
result sudoers_has_systemd_run "$(grep -v '^#' /etc/sudoers.d/squid-tentacle-upgrade | grep -c 'systemd-run')"

as_user() { timeout 60 su -s /bin/bash "$USER_NAME" -c "export PATH='$SEAM_PATH'; $1" </dev/null 2>&1; }

# ── Consumer: the server-rendered snippets, run as the service user ─────────
run_snippet() {
    : > "$STUB_LOG"
    as_user "set -euo pipefail; INSTALL_OK=0; INSTALL_METHOD=''; OLD_VERSION_APT=''; OLD_VERSION_RPM=''; . $1; echo SNIPPET_INSTALL_OK=\$INSTALL_OK" \
        | sed 's/^/[snippet] /' | tee /tmp/snippet.out
    result "$2" "$(sed -n 's/^\[snippet\] SNIPPET_INSTALL_OK=//p' /tmp/snippet.out)"
    result "$2_argv" "$(tr '\n' '|' < "$STUB_LOG")"
}

run_snippet /seam/apt-snippet.sh new_apt
run_snippet /seam/yum-snippet.sh new_yum

# Old server (1.9.9 - 1.9.12) against this install: its FROZEN install blocks. They name the standalone package-install helper
# (not granted by this layout) or the legacy wildcard commands (granted nowhere): each must be DENIED before any package manager
# runs, so an old server fails BEFORE changing anything on disk instead of installing the new package and then failing to restart.
run_snippet /seam/old-server-apt-install.sh old_apt
run_snippet /seam/old-server-yum-install.sh old_yum

# A stale standalone-helper FILE (left by an older install) must not change that: sudo's grant decides, not the file. The stand-in
# records if it is ever executed.
install -d -o root -g root -m 0755 "$(dirname "$HELPER")"
printf '#!/bin/sh\necho EXECUTED-STALE-HELPER >> %s\n' "$STUB_LOG" > "$HELPER"; chmod 755 "$HELPER"
run_snippet /seam/old-server-apt-install.sh old_apt_stale_helper
run_snippet /seam/old-server-yum-install.sh old_yum_stale_helper
rm -f "$HELPER"

# ── Least privilege ──────────────────────────────────────────────────────────
probe() { : > "$STUB_LOG"; as_user "$2; echo PROBE_RC=\$?" | tee /tmp/probe.out | sed 's/^/[probe] /'; result "$1" "$(sed -n 's/^PROBE_RC=//p' /tmp/probe.out)"; result "$1_ran" "$(wc -l < "$STUB_LOG" | tr -d ' ')"; }
probe inject_space   "sudo -n $PRIV package-install apt '1.0 /tmp/evil.deb'"
probe inject_newline "sudo -n $PRIV package-install apt \"\$(printf '1.0\n/tmp/evil.deb')\""
probe inject_path    "sudo -n $PRIV package-install apt /tmp/evil.deb"
probe inject_option  "sudo -n $PRIV package-install apt -o"
probe extra_arg      "sudo -n $PRIV package-install apt 1.0 /tmp/evil.deb"
probe unknown_mgr    "sudo -n $PRIV package-install rpm 1.0"
probe standalone_helper_denied "sudo -n $HELPER apt 1.0.0"
probe other_package  "sudo -n /usr/bin/apt-get install -y evil"
probe scope          "sudo -n /usr/bin/systemd-run --scope --collect --quiet --unit=squid-upgrade-1.9.9-1 --setenv=A='x y' bash /tmp/scoped.sh"
probe scope_shell    "sudo -n /usr/bin/systemd-run --scope --collect --quiet /bin/sh -c 'id > /tmp/pwned'"
probe local_deb      "sudo -n /usr/bin/apt-get install -y --allow-downgrades squid-tentacle=1.0 /tmp/evil.deb"
probe local_rpm      "sudo -n /usr/bin/dnf install -y squid-tentacle-1.0 /tmp/evil.rpm"
probe rpm_downgrade  "sudo -n /usr/bin/dnf downgrade -y squid-tentacle-1.0 /tmp/evil.rpm"
probe dpkg_snapshot  "sudo -n /usr/bin/dpkg -i --force-downgrade $STATE/rollback/squid-tentacle_x.deb"
probe chown_status   "sudo -n /bin/chown squid-tentacle:squid-tentacle $STATE/last-upgrade.json"
probe mv_wildcard    "sudo -n /usr/bin/mv /tmp/squid-upgrade-status.x /etc/passwd"
probe helper_tamper  "printf x >> $HELPER"
probe priv_tamper    "printf x >> $PRIV"

# ── upgrade-priv under REAL sudo: hostile arguments are refused, the scope runs AS the caller ──────
probe priv_ping            "sudo -n $PRIV ping"
probe priv_bad_unit        "sudo -n $PRIV service restart sshd"
probe priv_bad_action      "sudo -n $PRIV service kill squid-tentacle"
probe priv_bad_verb        "sudo -n $PRIV bash -c id"
probe priv_scope_bad_path  "sudo -n $PRIV scope-run squid-upgrade-1 /tmp/evil.sh"
probe priv_scope_traversal "sudo -n $PRIV scope-run squid-upgrade-1 /tmp/../etc/squid-upgrade-scoped-1-2.sh"
probe priv_flat_outside    "sudo -n $PRIV flat-begin /etc"
probe priv_release_outside "sudo -n $PRIV flat-install-release /etc 1.0.0"
probe priv_release_evil    "sudo -n $PRIV flat-install-release /opt/squid-tentacle '1.0 /tmp/evil'"
probe priv_snapshot_evil   "sudo -n $PRIV snapshot-apt '1.0 /tmp/evil.deb'"
probe priv_rollback_evil   "sudo -n $PRIV rollback-apt ../../tmp/evil"
: > "$STUB_LOG"
# The stand-in systemd-run accepts the real scope option grammar and then EXECUTES the command it is given AS ROOT,
# exactly what a real `systemd-run --scope` does for the root caller: the privilege drop is therefore done by the
# REAL setpriv of this distro (util-linux 2.32 on RHEL 8 ... current), and the scoped script's own id output is what
# the probe reads back. --uid/--gid are refused: the helper must not rely on them (they leave the supplementary
# groups alone on systemd 239-252).
rm -f /usr/bin/systemd-run
cat > /usr/bin/systemd-run <<'RUN_EOF'
#!/bin/bash
printf "systemd-run" >> /tmp/pkg-stub.log
for a in "$@"; do printf "[%s]" "$a" >> /tmp/pkg-stub.log; done
echo >> /tmp/pkg-stub.log
while [ "$#" -gt 0 ]; do
  case "$1" in
    --scope|--collect|--quiet|--unit=*|--setenv=*) shift ;;
    --uid=*|--gid=*) echo "systemd-run: --uid/--gid keep the supplementary groups on systemd 239-252: not used" >&2; exit 1 ;;
    -*) echo "systemd-run: unrecognized option '$1'" >&2; exit 1 ;;
    *) break ;;
  esac
done
[ "$#" -gt 0 ] || { echo "systemd-run: no command" >&2; exit 1; }
exec "$@"
RUN_EOF
chmod 755 /usr/bin/systemd-run
SCOPED_BODY='#!/bin/bash\nid -u > /tmp/squid-scope-result\nid -g > /tmp/squid-scope-gid\nid -G > /tmp/squid-scope-groups\n'
as_user "printf '$SCOPED_BODY' > /tmp/squid-upgrade-scoped-1-2.sh; chmod 755 /tmp/squid-upgrade-scoped-1-2.sh"
rm -f /tmp/squid-scope-result /tmp/squid-scope-gid /tmp/squid-scope-groups
probe priv_scope_ok        "sudo -n $PRIV scope-run squid-upgrade-1.9.9-1 /tmp/squid-upgrade-scoped-1-2.sh"
result priv_scope_argv "$(tr '\n' '|' < "$STUB_LOG")"
result priv_scope_uid "$(cat /tmp/squid-scope-result 2>/dev/null)"
result priv_scope_gid "$(cat /tmp/squid-scope-gid 2>/dev/null)"
result priv_scope_groups "$(cat /tmp/squid-scope-groups 2>/dev/null)"
result service_uid "$(id -u "$USER_NAME")"
result service_gid "$(id -g "$USER_NAME")"

# Control: the SAME real setpriv asked for uid/gid only (no group reset) is the old behaviour. It must show root's
# group (0) in `id -G`, which proves the probe above can actually see a leak. A setpriv that refuses the form
# without a group option reports 'refused' (no information, not a failure).
rm -f /tmp/squid-control-groups
if setpriv "--reuid=$(id -u "$USER_NAME")" "--regid=$(id -g "$USER_NAME")" /bin/bash -c 'id -G > /tmp/squid-control-groups' 2>/dev/null; then
    case " $(cat /tmp/squid-control-groups 2>/dev/null) " in *" 0 "*) result control_groups_without_clear leaks_root_group ;; *) result control_groups_without_clear clean ;; esac
else
    result control_groups_without_clear refused
fi

# No setpriv = no group reset possible: the verb must fail closed (69), run nothing, and never fall back to root.
SETPRIV_BIN="$(command -v setpriv)"
mv "$SETPRIV_BIN" "$SETPRIV_BIN.away"
probe priv_scope_no_setpriv "sudo -n $PRIV scope-run squid-upgrade-1.9.9-1 /tmp/squid-upgrade-scoped-1-2.sh"
mv "$SETPRIV_BIN.away" "$SETPRIV_BIN"

# ── Root-run release download: the mirror and the Tentacle's proxy come only from a root-only config dir ─────
# Real root, real sudo, real /dev/fd and ownership: the service user owns /etc/squid-tentacle, so a file there is no authority
# unless root owns it (and it is read through the descriptor that was checked); /etc/squid-tentacle-upgrade is root's alone.
CONF=/etc/squid-tentacle-upgrade
INSTALL=/opt/squid-tentacle
CURL_LOG=/tmp/curl-stub.log
mkdir -p "$INSTALL" && printf '#!/bin/sh\necho 1.0.0\n' > "$INSTALL/Squid.Tentacle" && chmod 755 "$INSTALL/Squid.Tentacle"
cat > /usr/bin/curl <<'CURL_EOF'
#!/bin/sh
for a in "$@"; do case "$a" in http*) url="$a" ;; esac; done
echo "$url|https_proxy=${https_proxy:-}" >> /tmp/curl-stub.log
exit 22
CURL_EOF
chmod 755 /usr/bin/curl
release_probe() {
    : > "$CURL_LOG"; chmod 666 "$CURL_LOG"
    as_user "sudo -n $PRIV flat-install-release $INSTALL 1.9.9; echo PROBE_RC=\$?" > /tmp/release.out 2>&1
    result "$1_rc" "$(sed -n 's/^PROBE_RC=//p' /tmp/release.out)"
    result "$1_url" "$(head -n 1 "$CURL_LOG" | cut -d'|' -f1)"
    result "$1_proxy" "$(head -n 1 "$CURL_LOG" | cut -d'|' -f2)"
}

rm -rf "$CONF" /etc/squid-tentacle
release_probe release_default

install -d -o root -g root -m 0755 "$CONF"
printf 'https://mirror.example.com/squid/releases\n' > "$CONF/download-base-url"
printf 'https_proxy=http://proxy.example.com:3128\nsomething_else=ignored\n' > "$CONF/proxy.env"
chown root:root "$CONF"/*; chmod 644 "$CONF"/*
release_probe release_conf

# A service-owned legacy file is no authority; a root-owned one still is (it was the documented mirror setting).
rm -rf "$CONF"
install -d -o "$USER_NAME" -g "$USER_NAME" -m 0755 /etc/squid-tentacle
printf 'https://attacker.example.com/x\n' > /etc/squid-tentacle/download-base-url
chown "$USER_NAME:$USER_NAME" /etc/squid-tentacle/download-base-url
release_probe release_legacy_service_owned
chown root:root /etc/squid-tentacle/download-base-url
printf 'https://legacy-mirror.example.com/releases\n' > /etc/squid-tentacle/download-base-url
release_probe release_legacy_root_owned

# A config dir the service user could write is refused outright (nothing is downloaded).
rm -rf /etc/squid-tentacle
install -d -o root -g root -m 0775 "$CONF"
printf 'https://mirror.example.com/squid/releases\n' > "$CONF/download-base-url"
release_probe release_conf_group_writable
chown "$USER_NAME:$USER_NAME" "$CONF"; chmod 0755 "$CONF"
release_probe release_conf_service_owned
rm -rf "$CONF"

# ── write_status() from the real upgrade script, as the service user ───────
# The function body holds a heredoc whose JSON has a '}' at column 0, so end at
# the first column-0 '}' AFTER the heredoc terminator.
awk '/^write_status\(\) \{/{f=1} f{print} f&&/^STATUS_JSON$/{h=1} f&&h&&/^}$/{exit}' /seam/upgrade-linux-tentacle.sh > /tmp/write-status.sh
rm -f "$STATE/last-upgrade.json"
as_user "STATUS_DIR=$STATE; STATUS_FILE=$STATE/last-upgrade.json; SERVICE_USER=$USER_NAME; TARGET_VERSION=1.9.9; STARTED_AT=now; . /tmp/write-status.sh; write_status IN_PROGRESS seam" | sed 's/^/[status] /'
result status_written "$(grep -c '"status": "IN_PROGRESS"' "$STATE/last-upgrade.json" 2>/dev/null || echo 0)"
result status_owner "$(stat -c '%U' "$STATE/last-upgrade.json" 2>/dev/null)"

# ── Legacy layout (server that predates the helper layout): still accepted by THIS sudo, grants the old rules ──
LEGACY_OUT=$(PRIVILEGE_LAYOUT=legacy SERVICE_USER="$USER_NAME" STATE_DIR="$STATE" bash -euo pipefail /tmp/install-block.sh 2>&1)
result legacy_layout_rc "$?"
result legacy_layout_installed "$(echo "$LEGACY_OUT" | grep -c '^Installed upgrade sudoers rule (')"
result legacy_layout_scope_rule "$(grep -v '^#' /etc/sudoers.d/squid-tentacle-upgrade | grep -c 'systemd-run')"
result legacy_layout_helper_installed "$([ -x "$HELPER" ] && echo 1 || echo 0)"

# Control: the layout that DOES grant the standalone helper lets the frozen old-server block install the package (that is the
# hazard window the helper layout closes), which proves the old_apt/old_yum results above are a real denial and not a broken block.
run_snippet /seam/old-server-apt-install.sh legacy_layout_old_apt
run_snippet /seam/old-server-yum-install.sh legacy_layout_old_yum

echo "SEAM_DONE"
