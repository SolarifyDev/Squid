#!/bin/bash
set -euo pipefail

# Squid Tentacle Linux Installer
# Usage: curl -fsSL https://raw.githubusercontent.com/SolarifyDev/Squid/main/deploy/scripts/install-tentacle.sh | sudo bash
# Or:    sudo bash install-tentacle.sh [--version 1.2.7] [--install-dir /opt/squid-tentacle]

BINARY_NAME="squid-tentacle"
VERSION="${TENTACLE_VERSION:-latest}"
INSTALL_DIR="${INSTALL_DIR:-/opt/squid-tentacle}"
DOWNLOAD_BASE="${DOWNLOAD_BASE:-https://github.com/SolarifyDev/Squid/releases}"
SERVER_URL="${SQUID_SERVER_URL:-}"
PRIVILEGE_LAYOUT_ARG=""

# Parse args
while [[ $# -gt 0 ]]; do
    case $1 in
        --version) VERSION="$2"; shift 2 ;;
        --install-dir) INSTALL_DIR="$2"; shift 2 ;;
        --server) SERVER_URL="$2"; shift 2 ;;
        --privilege-layout) PRIVILEGE_LAYOUT_ARG="$2"; shift 2 ;;
        *) echo "Unknown option: $1"; exit 1 ;;
    esac
done

# -- Privilege layout selection ------------------------------------------------
# The helper layout (root-owned helpers, no wildcard sudo rules) only works with
# a Squid server whose upgrade script drives it. Such a server advertises the
# capability below on its anonymous GET /api/setup/status; an older server does
# not. Pointing the installer at the server (--server URL, or SQUID_SERVER_URL)
# lets it ask. Server unknown / unreachable / not advertising => "legacy", the
# layout every installer wrote before, which the first in-UI upgrade by a
# capable server rewrites to "helper". Pinned against the server's constant by
# InstallTentacleSudoersTests.
PRIVILEGE_CAPABILITY="privilege-helper-upgrade"
# The helper layout's upgrade scope drops the service user's supplementary groups with setpriv (util-linux): without
# it the layout cannot be used safely, so such a host keeps the legacy layout, which still upgrades.
have_setpriv() { command -v setpriv >/dev/null 2>&1; }
# The install command a Squid server generates passes --privilege-layout helper: that server KNOWS it drives the helper
# layout, so there is nothing to ask (and the probe below, an HTTPS request, fails silently against a self-signed server
# certificate, which would leave such a host on the legacy layout). An explicit value skips the probe; absent = probe.
select_privilege_layout() {
    PRIVILEGE_LAYOUT="legacy"
    case "${PRIVILEGE_LAYOUT_ARG:-}" in
        ''|helper|legacy) ;;
        *) echo "Error: --privilege-layout must be 'helper' or 'legacy' (got '${PRIVILEGE_LAYOUT_ARG}')"; exit 1 ;;
    esac
    [ "${PRIVILEGE_LAYOUT_ARG:-}" != "legacy" ] || return 0

    if ! have_setpriv; then
        echo "Note: setpriv (util-linux) not found; keeping the legacy sudoers layout."
        return 0
    fi

    if [ "${PRIVILEGE_LAYOUT_ARG:-}" = "helper" ]; then
        PRIVILEGE_LAYOUT="helper"
        return 0
    fi

    [ -n "${SERVER_URL:-}" ] || return 0
    command -v curl >/dev/null 2>&1 || return 0

    if curl -fsS --max-time 10 "${SERVER_URL%/}/api/setup/status" 2>/dev/null | grep -q "\"${PRIVILEGE_CAPABILITY}\""; then
        PRIVILEGE_LAYOUT="helper"
    fi
}
select_privilege_layout
echo "Privilege layout: ${PRIVILEGE_LAYOUT}$([ "$PRIVILEGE_LAYOUT" = legacy ] && [ -z "$PRIVILEGE_LAYOUT_ARG" ] && echo ' (pass --server <url> of a current Squid server for the least-privilege layout)')"
# -- end privilege layout selection --------------------------------------------

# Detect architecture
ARCH=$(uname -m)
case $ARCH in
    x86_64)  RID_ARCH="x64" ;;
    aarch64) RID_ARCH="arm64" ;;
    arm64)   RID_ARCH="arm64" ;;
    *) echo "Error: Unsupported architecture: $ARCH"; exit 1 ;;
esac

# D2 (1.6.0): detect libc flavour so we pick the right self-contained
# .NET build. Alpine / Void / Chimera / Wolfi all ship musl-libc; a
# glibc-targeted `linux-x64` binary crashes at startup on any of them
# with cryptic "Error relocating ...: symbol not found" messages.
# `linux-musl-x64` is .NET's officially-supported RID for musl builds.
#
# Three-stage detection (audit D.4 fix, 1.6.x):
#   1. Env var override - SQUID_LIBC=musl|glibc  (explicit operator wins)
#   2. `ldd --version` output grep - works when ldd is installed
#      (Alpine's has `musl libc (x86_64) ...` on stderr; glibc prints
#      `ldd (GNU libc) ...` or `... GLIBC ...`)
#   3. File-existence fallback - `/lib/ld-musl-*` presence. Works on
#      minimal / distroless containers that strip ldd but keep the
#      dynamic linker itself. Catches Void + Wolfi + Chimera, which
#      D3's CI matrix can't easily smoke-test today.
# If none of the three says "musl", default to glibc - the majority case.
LIBC="${SQUID_LIBC:-}"

if [ -z "$LIBC" ]; then
    if command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl; then
        LIBC="musl"
    fi
fi

if [ -z "$LIBC" ]; then
    # File-glob fallback - compgen avoids bash-ism; a simple for-loop
    # over /lib/ld-musl-* works in POSIX sh too. If any match exists,
    # we're on musl.
    for ld_musl in /lib/ld-musl-* /usr/lib/ld-musl-*; do
        if [ -e "$ld_musl" ]; then
            LIBC="musl"
            break
        fi
    done
fi

if [ -z "$LIBC" ]; then
    LIBC="glibc"
fi

if [ "$LIBC" = "musl" ]; then
    RID="linux-musl-${RID_ARCH}"
else
    RID="linux-${RID_ARCH}"
fi

# Require root for default install dir
if [ "$INSTALL_DIR" = "/opt/squid-tentacle" ] && [ "$(id -u)" -ne 0 ]; then
    echo "Error: Root privileges required. Run with:"
    echo "  curl -fsSL https://raw.githubusercontent.com/SolarifyDev/Squid/main/deploy/scripts/install-tentacle.sh | sudo bash"
    echo ""
    echo "Or install to a user directory:"
    echo "  curl ... | INSTALL_DIR=\$HOME/.squid-tentacle bash"
    exit 1
fi

echo "=== Squid Tentacle Installer ==="
echo "Version:  ${VERSION}"
echo "Arch:     ${RID}"
echo "Install:  ${INSTALL_DIR}"
echo ""

# Install runtime dependencies (.NET 9 self-contained needs libicu + ca-certificates).
# Detect the host package manager and install silently if libicu is missing.
install_runtime_deps() {
    if ldconfig -p 2>/dev/null | grep -q "libicuuc"; then
        return 0
    fi

    echo "Installing runtime dependencies (libicu, ca-certificates)..."

    if command -v apt-get >/dev/null 2>&1; then
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq >/dev/null 2>&1 || true
        apt-get install -y -qq libicu-dev ca-certificates >/dev/null 2>&1
    elif command -v dnf >/dev/null 2>&1; then
        dnf install -y -q libicu ca-certificates >/dev/null
    elif command -v yum >/dev/null 2>&1; then
        yum install -y -q libicu ca-certificates >/dev/null
    elif command -v apk >/dev/null 2>&1; then
        apk add --no-cache --quiet icu-libs ca-certificates
    else
        echo "Warning: couldn't detect package manager - install libicu manually."
        return 1
    fi
}

install_runtime_deps || true

# Resolve download URL.
# GitHub Actions publishes two tar.gz per arch under each release tag:
#   squid-tentacle-${VERSION}-${RID}.tar.gz     (versioned)
#   squid-tentacle-${RID}.tar.gz                (unversioned "latest" copy)
#
# For "latest", use GitHub's /releases/latest/download redirect - always resolves.
# For a specific version, try the tag as-given first; if that 404s, fall back to "v"-prefixed.
SQUID_BASE_URL="${SQUID_BASE_URL:-https://squid.solarifyai.com}"

# -- Optimistic package-manager install (Phase 2 Part 2 symmetry) -------------
# Try our signed APT/RPM repo BEFORE falling back to a direct GitHub Releases
# tarball download. squid.solarifyai.com is Cloudflare-fronted so CN/slow-region
# clients are 5-10x faster via the package manager than via github.com/releases.
# Matches the 3-method priority order the in-UI upgrade flow uses:
# apt → yum → tarball.
#
# Only attempted for VERSION=latest because our reprepro config keeps a single
# version per (package, arch) - `apt install squid-tentacle=1.3.8` fails if
# stable currently has 1.4.1. Explicit --version installs keep going through
# tarball which is tag-pinned on GitHub Releases (retained per-tag forever).
#
# Operator can force-skip the package-manager path with NO_PKG_INSTALL=1 to
# reproduce the exact pre-Phase-2-Part-2 behaviour (for debugging).
PKG_INSTALL_DONE=0
if [ "$VERSION" = "latest" ] && [ "${NO_PKG_INSTALL:-0}" != "1" ]; then
    if command -v apt-get >/dev/null 2>&1; then
        echo "Attempting install via Squid APT repo (${SQUID_BASE_URL}/apt) - typically faster than GitHub direct..."

        install -m 0755 -d /etc/apt/keyrings
        if curl -fL --connect-timeout 15 --max-time 60 "${SQUID_BASE_URL}/public.key" 2>/dev/null \
             | gpg --dearmor -o /etc/apt/keyrings/squid.gpg 2>/dev/null; then
            chmod a+r /etc/apt/keyrings/squid.gpg
            ARCH_DEB=$(dpkg --print-architecture 2>/dev/null || echo amd64)
            echo "deb [arch=${ARCH_DEB} signed-by=/etc/apt/keyrings/squid.gpg] ${SQUID_BASE_URL}/apt stable main" \
                > /etc/apt/sources.list.d/squid.list

            if apt-get update -qq && \
               DEBIAN_FRONTEND=noninteractive apt-get install -y ${BINARY_NAME}; then
                echo "Installed ${BINARY_NAME} via APT"
                PKG_INSTALL_DONE=1
            else
                echo "APT install failed - falling back to tarball from GitHub Releases"
            fi
        else
            echo "Failed to fetch ${SQUID_BASE_URL}/public.key - APT repo unavailable, falling back to tarball"
            rm -f /etc/apt/sources.list.d/squid.list /etc/apt/keyrings/squid.gpg 2>/dev/null
        fi
    elif command -v dnf >/dev/null 2>&1 || command -v yum >/dev/null 2>&1; then
        echo "Attempting install via Squid YUM repo (${SQUID_BASE_URL}/rpm)..."

        if curl -fL --connect-timeout 15 --max-time 60 "${SQUID_BASE_URL}/rpm/squid-tentacle.repo" \
             -o /etc/yum.repos.d/squid-tentacle.repo 2>/dev/null; then
            YUM_BIN=$(command -v dnf || command -v yum)
            if $YUM_BIN install -y ${BINARY_NAME}; then
                echo "Installed ${BINARY_NAME} via $YUM_BIN"
                PKG_INSTALL_DONE=1
            else
                echo "$YUM_BIN install failed - falling back to tarball"
                rm -f /etc/yum.repos.d/squid-tentacle.repo 2>/dev/null
            fi
        fi
    fi
fi

# -- Tarball fallback - only if no package manager did the install ------------
TMP_DIR=$(mktemp -d)
trap 'rm -rf "$TMP_DIR"' EXIT

ARCHIVE_PATH="$TMP_DIR/tentacle.tar.gz"

# curl options for robustness against slow cross-border routes (China ↔
# GitHub can easily run 30-60s for a fresh connection + CDN handoff):
#   --connect-timeout 15  - cap TLS handshake (separate from --max-time)
#   --max-time 300        - 5 min overall budget per attempt (65 MB tarball
#                           over a slow link can take 2-3 min)
#   --retry 3 --retry-delay 5 --retry-all-errors
#                         - retry on network errors + 4xx + 5xx (default
#                           retry only covers transient network failures)
# Stderr is NOT silenced anymore - the previous `2>/dev/null` hid the real
# reason for failure (TLS timeout, DNS, cert, ...) behind a generic
# "Failed to download" message.
download_ok() {
    # --progress-bar: single clean line of ######### rather than the
    # default scrolling stats table (which is noisy in CI logs but
    # useless in interactive shell where we actually want to see
    # "am I hung, or just slow?").
    curl -fL --progress-bar \
         --connect-timeout 15 --max-time 300 \
         --retry 3 --retry-delay 5 --retry-all-errors \
         "$1" -o "$ARCHIVE_PATH"
}

# Verify the downloaded tarball against the published <archive>.sha256 companion - the same policy as the
# in-UI tarball upgrade and the root upgrade helper: a published, well-formed checksum MUST match (mismatch
# aborts before anything is extracted or installed); a missing or malformed one is accepted with a warning,
# so an install from a mirror or release that publishes none keeps working exactly as before.
verify_archive_checksum() {
    local url="$1" expected actual
    expected=$(curl -fsSL --connect-timeout 15 --max-time 10 "$url.sha256" 2>/dev/null | awk '{print $1}' | tr -d '[:space:]' || true)
    case "$expected" in *[!0-9a-fA-F]*) expected='' ;; esac
    [ "${#expected}" -eq 64 ] || expected=''

    if [ -z "$expected" ]; then
        echo "Warning: no valid $url.sha256 published; accepting the download unverified." >&2
        return 0
    fi

    actual=$(sha256sum "$ARCHIVE_PATH" | awk '{print $1}')

    if [ "$(printf '%s' "$actual" | tr 'A-F' 'a-f')" != "$(printf '%s' "$expected" | tr 'A-F' 'a-f')" ]; then
        echo "Error: SHA256 mismatch for $url (expected $expected, got $actual). Nothing was installed." >&2
        exit 7
    fi

    echo "SHA256 verified."
}

if [ "$PKG_INSTALL_DONE" != "1" ]; then
    if [ "$VERSION" = "latest" ]; then
        URL="${DOWNLOAD_BASE}/latest/download/${BINARY_NAME}-${RID}.tar.gz"
        echo "Downloading from ${URL}..."

        if ! download_ok "$URL"; then
            echo ""
            echo "Error: Failed to download latest release from ${URL}"
            echo "Possible causes (in order of likelihood):"
            echo "  1. GitHub + CDN slow from this region (China) → retry or pin --version X.Y.Z for a specific tag"
            echo "  2. No 'latest' release exists (check ${DOWNLOAD_BASE}/latest)"
            echo "  3. Outbound HTTPS to github.com blocked by firewall/proxy"
            echo "  4. For air-gapped installs, set DOWNLOAD_BASE to a private mirror"
            exit 1
        fi

        verify_archive_checksum "$URL"
    else
        # Try both tag formats: plain version (e.g. 1.2.7) and v-prefixed (e.g. v1.2.7).
        URL_PLAIN="${DOWNLOAD_BASE}/download/${VERSION}/${BINARY_NAME}-${VERSION}-${RID}.tar.gz"
        URL_V_PREFIXED="${DOWNLOAD_BASE}/download/v${VERSION}/${BINARY_NAME}-${VERSION}-${RID}.tar.gz"

        echo "Downloading from ${URL_PLAIN}..."

        if ! download_ok "$URL_PLAIN"; then
            echo "Tag '${VERSION}' not found (or network error), retrying with 'v${VERSION}'..."
            echo "Downloading from ${URL_V_PREFIXED}..."

            if ! download_ok "$URL_V_PREFIXED"; then
                echo ""
                echo "Error: Could not download ${VERSION} from either tag form."
                echo "  Tried: ${URL_PLAIN}"
                echo "  Tried: ${URL_V_PREFIXED}"
                echo "  Releases list: ${DOWNLOAD_BASE}"
                exit 1
            fi

            verify_archive_checksum "$URL_V_PREFIXED"
        else
            verify_archive_checksum "$URL_PLAIN"
        fi
    fi

    # Extract into a versioned ("blue-green") layout: the binary lives in
    # versions/<v> and a stable `current` symlink selects the active version.
    # A later in-UI upgrade activates a new version by atomically repointing
    # `current`, so it never touches the running version's directory — any
    # upgrade failure leaves the old version intact. tar contents are flat (no
    # wrapper dir), so stage first, then name the directory by the concrete
    # version the binary reports (works for both `latest` and explicit --version).
    STAGING_DIR="$TMP_DIR/extract"
    mkdir -p "$STAGING_DIR"
    tar xzf "$ARCHIVE_PATH" -C "$STAGING_DIR"

    chmod +x "$STAGING_DIR/Squid.Tentacle"

    RESOLVED_VERSION=$(timeout 10 "$STAGING_DIR/Squid.Tentacle" version </dev/null 2>/dev/null | head -1 | tr -cd '[:alnum:]._-' || true)

    if [ -n "$RESOLVED_VERSION" ]; then
        VERSION_DIR="$INSTALL_DIR/versions/$RESOLVED_VERSION"
        mkdir -p "$INSTALL_DIR/versions"

        # Replace any prior copy of this exact version, then move the staged tree in.
        if [ -d "$VERSION_DIR" ]; then rm -rf "$VERSION_DIR"; fi
        mv "$STAGING_DIR" "$VERSION_DIR"

        # Point `current` at the new version atomically (symlink rename is atomic).
        ln -sfn "$VERSION_DIR" "$INSTALL_DIR/current.tmp"
        mv -T "$INSTALL_DIR/current.tmp" "$INSTALL_DIR/current"

        VERSIONED=1
        echo "Installed versioned layout: current -> versions/$RESOLVED_VERSION"
    else
        # Best-effort fallback: the binary couldn't report its version (e.g. missing
        # runtime deps). Extract flat so the install still completes exactly as it did
        # before the versioned layout existed; the binary-verify step below surfaces
        # any real runtime problem. Never fail an install that used to succeed.
        echo "Warning: binary did not report a version; using flat layout (no versioned upgrades)."
        mkdir -p "$INSTALL_DIR"
        cp -a "$STAGING_DIR/." "$INSTALL_DIR/"
    fi
fi

# Resolve the directory holding the runnable binaries. Versioned (tarball) installs
# run through the stable `current` pointer; package-manager (apt/yum) installs are
# flat in $INSTALL_DIR. Everything below is layout-agnostic via $BIN_DIR.
if [ "${VERSIONED:-0}" = "1" ]; then
    BIN_DIR="$INSTALL_DIR/current"
else
    BIN_DIR="$INSTALL_DIR"
fi

# Make binaries executable. Calamari is spawned by Tentacle at runtime, so it also needs +x.
chmod +x "$BIN_DIR/Squid.Tentacle"
[ -f "$BIN_DIR/squid-calamari" ] && chmod +x "$BIN_DIR/squid-calamari"

# Well-known-name symlink at the install root. Stable across upgrades — for versioned
# installs it resolves through `current`, so the path survives a version swap.
ln -sf "$BIN_DIR/Squid.Tentacle" "$INSTALL_DIR/${BINARY_NAME}"

# Expose on PATH
if [ -d /usr/local/bin ]; then
    ln -sf "$INSTALL_DIR/${BINARY_NAME}" /usr/local/bin/${BINARY_NAME}
    echo "Installed: /usr/local/bin/${BINARY_NAME}"
else
    echo "Add to PATH: export PATH=\"${INSTALL_DIR}:\$PATH\""
fi

# Create a dedicated non-login system user that owns cert/config/workspace dirs.
# The systemd unit can then run with User=${SERVICE_USER} instead of root, so a
# compromised script payload can't pivot to root on the host. Skipped when
# --no-user is passed (for dev/test or when an operator wants to manage the
# identity themselves).
SERVICE_USER="${SERVICE_USER:-squid-tentacle}"
if [ "${CREATE_USER:-yes}" = "yes" ]; then
    if ! getent passwd "$SERVICE_USER" >/dev/null 2>&1; then
        if command -v useradd >/dev/null 2>&1; then
            useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER" 2>/dev/null || true
            echo "Created system user: ${SERVICE_USER}"
        elif command -v adduser >/dev/null 2>&1; then
            adduser --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER" 2>/dev/null || true
            echo "Created system user: ${SERVICE_USER}"
        fi
    fi
fi

# Create the system-scope config directory for multi-instance support.
# Register + run will read/write here; restricting to owner-only protects the
# API key and server thumbprint that get persisted after a successful `register`.
CONFIG_DIR="/etc/squid-tentacle"
if [ ! -d "$CONFIG_DIR" ]; then
    mkdir -p "$CONFIG_DIR/instances"
    chmod 700 "$CONFIG_DIR"
    echo "Created config dir: ${CONFIG_DIR}"
fi

# Workspace for script staging. Created upfront so the service user owns it
# (otherwise the first script run does it under root and permissions drift).
WORKSPACE_DIR="${WORKSPACE_DIR:-/squid/work}"
mkdir -p "$WORKSPACE_DIR"

# Upgrade state directory - consumed by upgrade-linux-tentacle.sh which writes
# /var/lib/squid-tentacle/last-upgrade.json on every upgrade attempt. Server
# reads this file on the next health check to learn the upgrade's outcome
# after the Halibut connection dies mid-restart. Pre-creating with correct
# owner avoids a sudo dance in the upgrade script and matches Octopus's
# "exit-code-to-disk" out-of-band reporting pattern.
STATE_DIR="/var/lib/squid-tentacle"
mkdir -p "$STATE_DIR"
chmod 755 "$STATE_DIR"

# -- rollback dir layout
if [ "$PRIVILEGE_LAYOUT" = "helper" ]; then
    # Auto-rollback snapshots live in the ROOT-owned /var/lib/squid-tentacle-rollback,
    # created and filled only by the upgrade-priv helper (root downloads the
    # previous package from the signed repo and records its checksum). They must
    # NOT live under $STATE_DIR: that directory is owned by the service user, and a
    # root-run dpkg over a file the service user can replace is a root shell. A
    # snapshot dir left by an older installer is removed: its content was written
    # by the service user and is not trusted.
    rm -rf "$STATE_DIR/rollback"
else
    # LEGACY layout (server predates the helper layout): Phase A's apt method writes the
    # previous-version .deb here AS $SERVICE_USER, so the directory must be writable by
    # that user; an upgrade by a capable server replaces it with the root-owned snapshot dir.
    mkdir -p "$STATE_DIR/rollback"
fi
# -- end rollback dir layout

# Transfer ownership to the service user if one exists.
if getent passwd "$SERVICE_USER" >/dev/null 2>&1; then
    chown -R "$SERVICE_USER:$SERVICE_USER" "$CONFIG_DIR" "$WORKSPACE_DIR" "$INSTALL_DIR" "$STATE_DIR" 2>/dev/null || true
    echo "Ownership set to ${SERVICE_USER}: ${CONFIG_DIR}, ${WORKSPACE_DIR}, ${INSTALL_DIR}, ${STATE_DIR}"
fi

# -- Auto-configure APT/RPM repo for in-UI upgrade method dispatch ----------
# Phase 2 Part 2: the upgrade bash script tries `apt-get install` and
# `dnf install` BEFORE falling back to direct tarball download. For those
# methods to actually match, our Squid repo must be configured here.
# Idempotent - re-running install-tentacle.sh will overwrite with current
# repo state, picking up GPG key rotations etc.
SQUID_BASE_URL="${SQUID_BASE_URL:-https://squid.solarifyai.com}"

if command -v apt-get >/dev/null 2>&1; then
    install -m 0755 -d /etc/apt/keyrings
    if curl -fsSL --max-time 30 "${SQUID_BASE_URL}/public.key" \
         | gpg --dearmor -o /etc/apt/keyrings/squid.gpg.tmp 2>/dev/null \
         && mv /etc/apt/keyrings/squid.gpg.tmp /etc/apt/keyrings/squid.gpg; then
        chmod a+r /etc/apt/keyrings/squid.gpg
        ARCH_DEB=$(dpkg --print-architecture 2>/dev/null || echo amd64)
        echo "deb [arch=${ARCH_DEB} signed-by=/etc/apt/keyrings/squid.gpg] ${SQUID_BASE_URL}/apt stable main" \
            > /etc/apt/sources.list.d/squid.list
        echo "Configured Squid APT repo: /etc/apt/sources.list.d/squid.list"

        # Force DIRECT connection for the Squid host only. Motivation:
        # users running transparent proxies (v2raya, clash, etc.) have seen
        # apt-get slow to ~90 KB/s while raw curl to the same host pulls at
        # 1.5+ MB/s. apt respects Acquire::http::Proxy system-wide, so the
        # proxy grabs every request. Scope the override to the exact host
        # derived from SQUID_BASE_URL - no impact on any other repo.
        SQUID_HOST=$(echo "${SQUID_BASE_URL}" | sed -E 's,^https?://([^/]+).*,\1,')
        cat > /etc/apt/apt.conf.d/99-squid-direct.conf <<APT_EOF
// Auto-generated by install-tentacle.sh. Forces DIRECT for the Squid APT
// host regardless of any system-wide proxy. Fixes slow apt-get downloads
// on hosts running transparent proxies (e.g. v2raya). Safe to delete.
Acquire::http::Proxy::${SQUID_HOST} "DIRECT";
Acquire::https::Proxy::${SQUID_HOST} "DIRECT";
APT_EOF
        echo "Configured proxy bypass: /etc/apt/apt.conf.d/99-squid-direct.conf (${SQUID_HOST} → DIRECT)"
    else
        echo "Warning: failed to fetch ${SQUID_BASE_URL}/public.key - APT repo NOT configured."
        echo "  In-UI upgrades will fall back to direct tarball download (still works)."
        rm -f /etc/apt/keyrings/squid.gpg.tmp
    fi
fi

if command -v dnf >/dev/null 2>&1 || command -v yum >/dev/null 2>&1; then
    if curl -fsSL --max-time 30 "${SQUID_BASE_URL}/rpm/squid-tentacle.repo" \
         -o /etc/yum.repos.d/squid-tentacle.repo.tmp; then
        mv /etc/yum.repos.d/squid-tentacle.repo.tmp /etc/yum.repos.d/squid-tentacle.repo
        echo "Configured Squid RPM repo: /etc/yum.repos.d/squid-tentacle.repo"
    else
        echo "Warning: failed to fetch ${SQUID_BASE_URL}/rpm/squid-tentacle.repo - RPM repo NOT configured."
        echo "  In-UI upgrades will fall back to direct tarball download (still works)."
        rm -f /etc/yum.repos.d/squid-tentacle.repo.tmp
    fi
fi

# -- Sudoers rule for the upgrade flow ----------------------------------------
# The upgrade bash script runs as the service user, and so does every
# deployment script. Whatever that user may sudo is therefore a root shell for
# any deployment script. Two layouts exist (see "Privilege layout selection"):
#
#   helper  - the grant is ONLY the root-owned upgrade-priv helper, which
#             validates its own arguments (plus fixed-argument mkdir/fuser). Its
#             fixed verbs: install the package (package-install: apt|dnf|yum + a
#             strictly validated version), detach the caller's own script into a
#             systemd scope (it runs AS the service user), restart the unit,
#             swap/replace the install dir, root-owned checksummed rollback
#             snapshot, log. There is deliberately NO separately granted
#             package-install helper: an older Squid server only knows that one,
#             and must fail before it changes anything on the host.
#             No wildcard rule (sudo-rs rejects wildcards in arguments).
#   legacy  - the transitional pre-helper grant, written ONLY when the Squid
#             server this host will talk to cannot drive the helpers (an older
#             server's upgrade script asks for exactly these commands). The first
#             in-UI upgrade by a server that can, rewrites the host to "helper".
#
# The text of both helpers and of the helper-layout sudoers file is the SSOT in
# src/Squid.Core/Resources/Upgrade/ (the server embeds the same bytes to refresh
# legacy hosts during an in-UI upgrade); the copies below are pinned
# byte-for-byte by InstallTentacleSudoersTests.
PACKAGE_INSTALL_HELPER="/usr/libexec/squid-tentacle/package-install"
UPGRADE_PRIV_HELPER="/usr/libexec/squid-tentacle/upgrade-priv"

# Root-owned dir + file: NOT under $INSTALL_DIR (chown'd to the service user
# above) - a helper the service user could rewrite would be a root shell.
# Reads the helper body from stdin (quoted heredoc: byte-exact).
install_root_helper() {
    helper_path="$1"
    if install -d -o 0 -g 0 -m 0755 "$(dirname "$helper_path")" \
        && cat > "${helper_path}.tmp"; then
        chown 0:0 "${helper_path}.tmp"
        chmod 0755 "${helper_path}.tmp"
        mv -f "${helper_path}.tmp" "$helper_path"
        echo "Installed root-owned helper: ${helper_path}"
    else
        rm -f "${helper_path}.tmp" 2>/dev/null || true
        echo "Warning: could not install ${helper_path}; in-UI upgrades will not work on this host."
    fi
}

if getent passwd "$SERVICE_USER" >/dev/null 2>&1 && [ -d /etc/sudoers.d ]; then
    # Package installation is granted ONLY through the upgrade-priv helper in the helper layout: a standalone
    # helper left by an older install is no longer granted, and is removed.
    if [ "$PRIVILEGE_LAYOUT" = "helper" ]; then
    rm -f "$PACKAGE_INSTALL_HELPER"
    install_root_helper "$UPGRADE_PRIV_HELPER" <<'PRIV_EOF'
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
PRIV_EOF

    SUDOERS_FILE="/etc/sudoers.d/squid-tentacle-upgrade"
    cat > "${SUDOERS_FILE}.tmp" <<SUDOERS_EOF
# Auto-generated by install-tentacle.sh (refreshed by the in-UI upgrade).
# Remove this file to disable in-UI upgrades (they will fail on sudo, not hang).
#
# Least privilege: the service user is granted ONLY the root-owned upgrade-priv
# helper, which validates its own arguments, plus a few fixed-argument commands. There is
# deliberately NO wildcard rule and NO generic escalation (systemd-run, apt-get,
# dpkg, dnf, mv, chown ...): every deployment script runs as the service user,
# so anything it can sudo is a root shell for any deployment script.
#
# Both sudo implementations must accept this file: classic sudo and sudo-rs
# (which rejects any wildcard inside a command argument). A helper rule is a
# bare path - both treat it as "any arguments"; the helper does the check.
#
# COMPATIBILITY: this layout needs a Squid server whose upgrade script calls the
# upgrade-priv helper; such a server advertises the capability
# 'privilege-helper-upgrade' on its anonymous GET /api/setup/status. The
# installer only writes this file after seeing that capability (install-tentacle.sh
# --server URL); otherwise it writes the older layout, which the first in-UI
# upgrade by a capable server rewrites to this one. An OLDER server pointed at a
# host that already has this file asks for the standalone package-install helper
# and for 'sudo systemd-run ...'. Neither is granted, so its upgrade fails at its
# very first privileged step, BEFORE anything on the host has changed (it cannot
# install the new package and then fail to restart). Upgrade the Squid server first.
#
# IMPORTANT: sudo matches command paths by string equality, NOT symlink
# resolution, so the usrmerge-ambiguous system tools are listed under both
# /bin and /usr/bin.
#
# IMPORTANT: this text is written through an UNQUOTED heredoc by the installer
# so bash can expand the variables below. That same mode runs command
# substitution on any backtick pair, even inside comments - never use
# backticks in this file.

# (1) Upgrade privileges - root-owned helper with fixed verbs: install the
# squid-tentacle package (package-install, accepts only apt|dnf|yum and a strict
# version), detach the caller's own script into a systemd scope (it runs as the
# caller, not root), restart the tentacle unit, swap a service-owned install dir,
# take and apply a root-owned rollback snapshot, write the upgrade log. Package
# installation is deliberately reachable ONLY through this helper.
${SERVICE_USER} ALL=(root) NOPASSWD: ${UPGRADE_PRIV_HELPER}

# (2) State dir creation - fixed arguments, nothing to inject.
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/mkdir -p ${STATE_DIR}
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/mkdir -p ${STATE_DIR}

# (3) dpkg lock probing - fuser needs root to read the lock fd.
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/fuser /var/lib/dpkg/lock-frontend
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/fuser /var/lib/dpkg/lock-frontend
SUDOERS_EOF
    # visudo -c validates the file; if it rejects, we skip install rather
    # than corrupt sudoers (a broken sudoers locks out root on strict configs).
    # `if VAR=$(...); then` is the ONLY form that exempts the assignment from
    # `set -e` - a plain `VAR=$(failing); if [ $? ...` aborts the script.
    if VISUDO_OUTPUT=$(visudo -c -f "${SUDOERS_FILE}.tmp" 2>&1); then
        chmod 440 "${SUDOERS_FILE}.tmp"
        mv "${SUDOERS_FILE}.tmp" "${SUDOERS_FILE}"
        echo "Installed upgrade sudoers rule: ${SUDOERS_FILE}"
        # visudo only proves the file PARSES; ask sudo itself, as the service
        # user, that it actually grants each helper (never prompts: -n).
        probe_sudo_grant() {
            su -s /bin/sh "$SERVICE_USER" -c "sudo -n -l $1" </dev/null >/dev/null 2>&1 \
                || echo "Warning: sudo does not grant '$1' to $SERVICE_USER; in-UI upgrades may not work on this host."
        }
        probe_sudo_grant "$UPGRADE_PRIV_HELPER package-install apt 1.0.0"
        probe_sudo_grant "$UPGRADE_PRIV_HELPER ping"
    else
        echo "Warning: generated sudoers rule failed validation; NOT installed. In-UI upgrades will fail on sudo."
        echo "  visudo output:"
        echo "${VISUDO_OUTPUT}" | sed 's/^/    /'
    fi
    rm -f "${SUDOERS_FILE}.tmp"
    else
    # LEGACY layout: byte-for-byte what installers wrote before the helper layout, for a server that predates it.
    # The standalone package-install helper is what that older server calls (and the legacy sudoers below grants).
    install_root_helper "$PACKAGE_INSTALL_HELPER" <<'HELPER_EOF'
#!/bin/sh
# squid-tentacle package-install helper. Installed by install-tentacle.sh,
# root-owned 0755. The in-UI upgrade runs it through sudo as the service
# user, so it is the ONLY package-manager entry point that user has:
#   package-install apt|dnf|yum VERSION
# VERSION is the full package version (rpm: VERSION-RELEASE). It must start
# with a digit and contain only [A-Za-z0-9._+~-]: no spaces, newlines, '/',
# '=', ':' or globs, so it can never smuggle in a second package, a local
# .deb/.rpm path or a package-manager option.
set -eu
SAFE_PATH=/usr/sbin:/usr/bin:/sbin:/bin
PATH=$SAFE_PATH
LC_ALL=C
export PATH LC_ALL
usage() { echo "usage: package-install apt|dnf|yum VERSION" >&2; exit 64; }
[ "$#" -eq 2 ] || usage
MANAGER=$1
VERSION=$2
case "$VERSION" in
    ''|[!0-9]*|*[!A-Za-z0-9._+~-]*) echo "package-install: rejected version" >&2; exit 65 ;;
esac
[ "${#VERSION}" -le 64 ] || { echo "package-install: rejected version (too long)" >&2; exit 65; }
case "$MANAGER" in
    apt)
        env -i PATH="$SAFE_PATH" apt-get update -qq -o Dir::Etc::sourcelist=sources.list.d/squid.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0 -o Acquire::http::Timeout=60 -o Acquire::Retries=1
        exec env -i PATH="$SAFE_PATH" DEBIAN_FRONTEND=noninteractive apt-get install -y --allow-downgrades -o Acquire::http::Timeout=120 -o Acquire::Retries=1 "squid-tentacle=$VERSION"
        ;;
    dnf|yum)
        exec env -i PATH="$SAFE_PATH" "$MANAGER" install -y "squid-tentacle-$VERSION"
        ;;
    *) usage ;;
esac
HELPER_EOF

    SUDOERS_FILE="/etc/sudoers.d/squid-tentacle-upgrade"
    cat > "${SUDOERS_FILE}.core" <<SUDOERS_CORE_EOF
# Auto-generated by install-tentacle.sh.
# Remove this file to disable in-UI upgrades (they'll prompt for password and hang).
#
# IMPORTANT: sudo matches command paths by string equality, NOT symlink
# resolution. On modern Ubuntu/Debian with usrmerge, /bin/mkdir is a symlink
# to /usr/bin/mkdir but sudo only matches whatever absolute path it resolves
# from the user's PATH. Since PATH lists /usr/bin before /bin, sudo typically
# resolves to /usr/bin/ on these systems. We list BOTH paths so the rules
# work pre- and post-usrmerge.
#
# CORE rules: no wildcard inside any command argument (sudo-rs rejects
# those) - only the standalone trailing '*' on systemd-run, which every
# supported sudo accepts.
#
# IMPORTANT: this heredoc is UNQUOTED so bash can expand SERVICE_USER and
# STATE_DIR. That same unquoted mode makes bash run command substitution on
# any backtick pair, even inside comments - do NOT use backticks anywhere
# between here and SUDOERS_CORE_EOF.

# (1) Scope detach - the single hard privilege. Everything inside the scope
# inherits root from this sudo, so post-scope ops don't need sudoers entries.
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/systemd-run --scope --collect --quiet *
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/systemd-run --scope --collect --quiet *

# (2) Package install - bare path, no arguments listed: sudo passes any
# arguments and the root-owned helper itself accepts only
# (apt|dnf|yum, strict version). Do NOT append a '*': sudo-rs before 0.2.13
# reads it as a literal argument and the rule would never match.
${SERVICE_USER} ALL=(root) NOPASSWD: ${PACKAGE_INSTALL_HELPER}

# (3) Pre-scope status file writes - write_status() runs before scope entry.
# The status file itself is moved into place without sudo (STATE_DIR is
# owned by the service user); mkdir/chown stay for hosts where it is not.
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/mkdir -p ${STATE_DIR}
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/mkdir -p ${STATE_DIR}
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/chown ${SERVICE_USER}\:${SERVICE_USER} ${STATE_DIR}/last-upgrade.json
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/chown ${SERVICE_USER}\:${SERVICE_USER} ${STATE_DIR}/last-upgrade.json

# (4) Auto-rollback snapshot dir (C1, 1.6.0).
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/mkdir -p ${STATE_DIR}/rollback
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/mkdir -p ${STATE_DIR}/rollback

# (5) dpkg lock probing (A3, 1.6.0). Phase A apt method polls
# /var/lib/dpkg/lock-frontend to detect known background updaters
# (apt-daily, unattended-upgrades) before apt install. fuser needs root
# to read the lock fd. Both /bin and /usr/bin paths for usrmerge compat.
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/fuser /var/lib/dpkg/lock-frontend
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/fuser /var/lib/dpkg/lock-frontend
SUDOERS_CORE_EOF
    cat > "${SUDOERS_FILE}.legacy" <<SUDOERS_LEGACY_EOF

# LEGACY rules - the pre-1.9.9 argument-wildcard forms, kept verbatim so a
# Squid server older than this installer (which issues these exact commands
# instead of calling the package-install helper) still upgrades this host.
# Installed only where visudo accepts them (classic sudo); sudo-rs rejects
# in-argument wildcards, so there this block is dropped and CORE stands
# alone. Do NOT use backticks between here and SUDOERS_LEGACY_EOF (unquoted
# heredoc - see the CORE block note).
#
# Colon escape: the \:\: below maps to literal :: in the compiled rule.
# sudoers treats : as a field separator, rejecting an un-escaped :: with
# a syntax error at the second colon; \: is the documented escape.
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/apt-get update
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/apt-get update -qq
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/apt-get update -qq -o Dir\:\:Etc\:\:sourcelist=sources.list.d/squid.list -o Dir\:\:Etc\:\:sourceparts=- -o APT\:\:Get\:\:List-Cleanup=0 -o Acquire\:\:http\:\:Timeout=60 -o Acquire\:\:Retries=1
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/apt-get install -y --allow-downgrades squid-tentacle=*
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/apt-get install -y --allow-downgrades -o Acquire\:\:http\:\:Timeout=120 -o Acquire\:\:Retries=1 squid-tentacle=*
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/dnf install -y squid-tentacle-*
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/yum install -y squid-tentacle-*
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/mv /tmp/squid-upgrade-status.* ${STATE_DIR}/last-upgrade.json
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/mv /tmp/squid-upgrade-status.* ${STATE_DIR}/last-upgrade.json
${SERVICE_USER} ALL=(root) NOPASSWD: /bin/mv /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb.tmp /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/mv /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb.tmp /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/dpkg -i --force-downgrade /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/dnf downgrade -y squid-tentacle-*
${SERVICE_USER} ALL=(root) NOPASSWD: /usr/bin/yum downgrade -y squid-tentacle-*
SUDOERS_LEGACY_EOF
    cat "${SUDOERS_FILE}.core" "${SUDOERS_FILE}.legacy" > "${SUDOERS_FILE}.tmp"
    # visudo -c validates the file; if it rejects, we skip install rather
    # than corrupt sudoers (a broken sudoers locks out root on strict configs).
    # Capture stderr so operators can diagnose a template bug (don't swallow
    # silently - that hid a `::` escape bug for an entire release cycle).
    # `if VAR=$(...); then` is the ONLY form that exempts the assignment from
    # `set -e` - a plain `VAR=$(failing); if [ $? ...` aborts the script.
    SUDOERS_INSTALLED=""
    if VISUDO_OUTPUT=$(visudo -c -f "${SUDOERS_FILE}.tmp" 2>&1); then
        SUDOERS_INSTALLED="core+legacy"
    elif VISUDO_CORE_OUTPUT=$(visudo -c -f "${SUDOERS_FILE}.core" 2>&1); then
        cp "${SUDOERS_FILE}.core" "${SUDOERS_FILE}.tmp"
        SUDOERS_INSTALLED="core"
        echo "Note: this sudo rejects the legacy wildcard sudoers rules (expected with sudo-rs); installing the core rules only."
        echo "  Servers older than this installer will fall back to the tarball upgrade method on this host."
    fi
    if [ -n "$SUDOERS_INSTALLED" ]; then
        chmod 440 "${SUDOERS_FILE}.tmp"
        mv "${SUDOERS_FILE}.tmp" "${SUDOERS_FILE}"
        echo "Installed upgrade sudoers rule (${SUDOERS_INSTALLED}): ${SUDOERS_FILE}"
        # visudo only proves the file PARSES. Some sudo versions parse a rule
        # they then never match (sudo-rs before 0.2.13 reads the trailing '*'
        # on systemd-run literally), so ask sudo itself, as the service user.
        # sudo -l needs the command to exist, so systemd-run is only probed
        # where it is installed.
        probe_sudo_grant() {
            su -s /bin/sh "$SERVICE_USER" -c "sudo -n -l $1" </dev/null >/dev/null 2>&1 \
                || echo "Warning: sudo does not grant '$1' to $SERVICE_USER; in-UI upgrades may not work on this host."
        }
        probe_sudo_grant "$PACKAGE_INSTALL_HELPER apt 1.0.0"
        SCOPE_BIN=$(command -v systemd-run || true)
        [ -z "$SCOPE_BIN" ] || probe_sudo_grant "$SCOPE_BIN --scope --collect --quiet /bin/true"
    else
        echo "Warning: generated sudoers rule failed validation; NOT installed. In-UI upgrades will prompt for password and hang."
        echo "  visudo output:"
        echo "${VISUDO_OUTPUT}" | sed 's/^/    /'
        echo "${VISUDO_CORE_OUTPUT:-}" | sed 's/^/    /'
    fi
    rm -f "${SUDOERS_FILE}.tmp" "${SUDOERS_FILE}.core" "${SUDOERS_FILE}.legacy"
    fi
fi

# Verify binary is runnable (use the `help` subcommand - `--help` is routed to RunCommand in Program.cs).
if command -v ${BINARY_NAME} >/dev/null 2>&1; then
    if ${BINARY_NAME} help >/dev/null 2>&1; then
        echo "Verified: ${BINARY_NAME} executable"
    else
        echo "Warning: ${BINARY_NAME} installed but did not run successfully."
        echo "  Check glibc version (.NET 9 self-contained requires glibc 2.31+):"
        echo "    ldd --version | head -1"
    fi
fi

echo ""
echo "=== Installation Complete ==="
echo ""
echo "Next steps:"
# `sudo` on register is required - without it the persisted config lands in
# ~/.config/squid-tentacle/... (invoking user's home), but the systemd unit
# runs as the dedicated squid-tentacle system user, which reads from
# /etc/squid-tentacle/... Mismatch → service crash-loops on
# UnauthorizedAccessException. Register as root → config in /etc → post-register
# chown hands it to the service user.
echo "  sudo squid-tentacle register \\"
echo "    --server https://your-squid-server:7078 \\"
echo "    --api-key API-XXXX \\"
echo "    --role web-server \\"
echo "    --environment Production \\"
echo "    --flavor Tentacle"
echo "  sudo squid-tentacle service install"
