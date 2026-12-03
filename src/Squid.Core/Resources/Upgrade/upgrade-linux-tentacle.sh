#!/usr/bin/env bash
# ==============================================================================
# Squid Tentacle self-upgrade script
# ------------------------------------------------------------------------------
# Sent over a Halibut polling RPC by the server's LinuxTentacleUpgradeStrategy
# at ScriptIsolationLevel.FullIsolation, so the agent serialises this behind
# any in-flight deployment scripts — we never restart a tentacle mid-deploy.
#
# Placeholders ({{...}}) are filled by the server before transmission.
#
# ARCHITECTURE (Phase 1 + 2):
#   Phase A (in tentacle cgroup, Halibut sees logs):
#     • Common pre-flight (arch, systemd version, flock idempotency, status).
#     • INSTALL_METHODS block (server-injected): ordered apt -> yum ->
#       tarball-marker dispatch (Phase 2). The first method whose detection
#       branch matches sets INSTALL_OK=1.
#     • If INSTALL_METHOD=tarball, the existing tarball download/verify/extract
#       block runs (separate from the marker so its ~80 lines stay in the
#       template, not in C#).
#     • Re-exec into a transient `systemd-run --scope` so the next phase
#       survives the upcoming `systemctl restart squid-tentacle`.
#
#   Phase B (in scope cgroup, separate from tentacle):
#     • Conditional swap: tarball method requires `mv .bak / mv staging`;
#       apt/yum methods are no-ops here (the package manager already wrote
#       /opt/squid-tentacle/).
#     • `systemctl restart squid-tentacle`.
#     • Health poll + version verify.
#     • Status file at /var/lib/squid-tentacle/last-upgrade.json (Octopus
#       parity: server reads on next health check via Capabilities RPC).
#
# Status progression:
#   IN_PROGRESS → SWAPPED → SUCCESS
#                          → ROLLED_BACK (tarball: .bak restored; apt/yum: see ROLLBACK_NEEDED)
#                          → ROLLBACK_NEEDED (apt/yum: operator must downgrade manually)
#                          → ROLLBACK_CRITICAL_FAILED (rollback itself failed)
#
# Exit codes (Halibut-visible, from PRE-scope phase):
#   0   — dispatched to scope OR no-op (already on target version)
#   1   — unsupported architecture
#   2   — download failure (tarball method only)
#   3   — missing binary in extracted archive
#   5   — insufficient disk space
#   6   — target tarball URL not reachable (tarball method only)
#   7   — SHA256 mismatch
#   8   — libc/glibc compat probe found unresolved deps in new binary
#   12  — systemd too old for `systemd-run --scope` (needs v239+)
#   13  — failed to spawn the scope
#   14  — no install method succeeded (apt+yum+tarball all skipped or failed)
# ==============================================================================
set -euo pipefail

# ── Arch detection MUST run before DOWNLOAD_URL is assigned ───────────────────
ARCH=$(uname -m)
case "$ARCH" in
  x86_64)         RID="linux-x64"   ;;
  aarch64|arm64)  RID="linux-arm64" ;;
  *) echo "::error:: Unsupported architecture: $ARCH"; exit 1 ;;
esac

TARGET_VERSION="{{TARGET_VERSION}}"
DOWNLOAD_URL="{{DOWNLOAD_URL}}"
EXPECTED_SHA256="{{EXPECTED_SHA256}}"
INSTALL_DIR="{{INSTALL_DIR}}"
SERVICE_NAME="{{SERVICE_NAME}}"
SERVICE_USER="{{SERVICE_USER}}"
HEALTHCHECK_URL="{{HEALTHCHECK_URL}}"
# Post-restart healthcheck poll count — server-substituted from
# LinuxTentacleUpgradeStrategy.ResolveHealthcheckRetries (default 90 ×
# 1s = 90s window). Operator override via
# SQUID_TARGET_LINUX_TENTACLE_HEALTHCHECK_RETRIES. J.L.E.6 parity with
# Windows J.E.5 hardening.
HEALTHCHECK_RETRIES={{HEALTHCHECK_RETRIES}}
# Root-owned helpers of the least-privilege layout (see install-tentacle.sh). Paths are the SSOT
# constants LinuxPackageInstallHelper.FilePath / LinuxUpgradePrivHelper.FilePath.
PACKAGE_INSTALL_HELPER="{{PACKAGE_INSTALL_HELPER}}"
UPGRADE_PRIV_HELPER="{{UPGRADE_PRIV_HELPER}}"
# The server's tarball mirror when it is not the default ("" = the default): the root-run refresh persists it for the
# root-owned tarball download (see persist_upgrade_config), which cannot see this script's variables.
DOWNLOAD_BASE_URL_OVERRIDE="{{DOWNLOAD_BASE_URL_OVERRIDE}}"

# State directory — server-substituted from LinuxTentacleUpgradeStrategy.
# Default `/var/lib/squid-tentacle` matches what install-tentacle.sh
# creates + chowns. Operator override via SQUID_TARGET_LINUX_TENTACLE_STATE_DIR
# for FHS-strict deployments / container volume mounts / E2E test isolation.
# Pinned by `LinuxTentacleUpgradeStrategyTests.StateDirEnvVar_*` + the .sh
# placeholder drift detector in Squid.LinuxTentacleE2ETests.
STATUS_DIR="{{STATE_DIR}}"
STATUS_FILE="$STATUS_DIR/last-upgrade.json"
# Lock file lives in the service-user-owned state dir (NOT /tmp) so a stale
# root-owned lock left by a previous debug session / failed scope run can't
# block squid-tentacle's Phase A from starting a new upgrade. /tmp's sticky
# bit means the service user can't unlink a root-owned file there without
# sudo — a state we'd then need another sudoers rule to recover from.
# STATUS_DIR is always squid-tentacle-owned (set up by install-tentacle.sh),
# and Phase B's touch of an existing squid-tentacle-owned file doesn't
# change ownership, so the lock stays squid-tentacle-writable forever.
#
# CONCURRENCY: deliberately a single per-host file name, not per-target-
# version. Pre-1.6.x the name included the target version, which meant
# two concurrent operator clicks targeting different versions each got
# their own flock, then raced the system-wide dpkg lock plus the single
# status file plus the single events file. Pinned by
# Script_LockFile_SingleFileAcrossAllVersions_NotVersionedPerTarget.
LOCK_FILE="$STATUS_DIR/upgrade.lock"

# ── Status file helper — atomic write via temp+rename ─────────────────────────
# Deterministic tempfile path so the sudoers `mv` rule can match precisely:
# always /tmp/squid-upgrade-status.XXXXXX (world-writable, no sudo to write),
# then `sudo mv` it into STATUS_DIR (root-owned, needs sudo). Previous
# implementation tried `mktemp $STATUS_DIR/.last-upgrade.XXX` first and fell
# back to bare `mktemp` (= /tmp/tmp.XXX) on failure — making the eventual
# path ambiguous and breaking the sudoers pattern match when the fallback
# fired. See the install-tentacle.sh sudoers rules for the matching pattern.
#
# Schema version 2 (1.5.0+): added startedAt (immutable across writes) and
# scriptPid so the server can distinguish "upgrade genuinely in progress"
# from "stale IN_PROGRESS left by a crashed script". Server reads status
# file via CapabilitiesService and applies staleness heuristic:
# IN_PROGRESS + startedAt > 10 min ago → auto-clear the stuck server task
# and the Redis dispatch lock so next click proceeds. Schema v1 agents
# (1.4.x) are backward-compatible; server degrades to "never auto-clear".
#
# STARTED_AT_EPOCH is captured once at script start (right below in the
# outer block) so every write_status call during THIS invocation stamps
# the same startedAt — treating "when did THIS upgrade attempt begin".
write_status() {
  local status="$1"
  local detail="${2:-}"
  local now
  now=$(date -u +"%Y-%m-%dT%H:%M:%SZ")
  sudo mkdir -p "$STATUS_DIR" 2>/dev/null || true
  local tmp
  tmp=$(mktemp /tmp/squid-upgrade-status.XXXXXX)
  cat > "$tmp" <<STATUS_JSON
{
  "schemaVersion": 2,
  "targetVersion": "$TARGET_VERSION",
  "installMethod": "${INSTALL_METHOD:-unknown}",
  "status": "$status",
  "startedAt": "$STARTED_AT",
  "updatedAt": "$now",
  "scriptPid": $$,
  "detail": "$detail"
}
STATUS_JSON
  # Both 2>/dev/null || true on each step — status-file write failures must
  # never abort the upgrade itself. If sudoers is misconfigured the upgrade
  # still succeeds; only the "last upgrade" JSON won't update. Server falls
  # back to the next Capabilities health check to infer outcome from version.
  # Plain mv first: STATUS_DIR is owned by the service user on every install
  # (install-tentacle.sh chowns it), so no privilege is needed. sudo mv stays
  # as the fallback for hosts where it is root-owned; its sudoers rule uses an
  # argument wildcard that sudo-rs rejects, so it cannot be the primary path.
  mv "$tmp" "$STATUS_FILE" 2>/dev/null || sudo mv "$tmp" "$STATUS_FILE" 2>/dev/null || { rm -f "$tmp"; return; }
  # The Tentacle (service user) reads this file to report the upgrade outcome, so it must end up owned by
  # the service user on EVERY path. In the root scope (legacy hosts) the file we just moved is root-owned
  # (mktemp 0600 as root): chown it, exactly as before. In the service-user scope (helper layout) the mv
  # already left it ours and there is no chown rule to lean on; only the sudo-mv fallback (root-owned
  # state dir) can leave it root-owned there. The file is the one we just renamed into place, so the chown
  # cannot be steered through a symlink.
  if [ "$(id -u)" = "0" ]; then
    chown "$SERVICE_USER:$SERVICE_USER" "$STATUS_FILE" 2>/dev/null || true
  else
    [ -O "$STATUS_FILE" ] || sudo chown "$SERVICE_USER:$SERVICE_USER" "$STATUS_FILE" 2>/dev/null || true
  fi
}

# Captured once at script start so every write_status during this invocation
# stamps the SAME startedAt (immutable within one upgrade attempt). If this
# is the scope-phase re-exec (SQUID_UPGRADE_SCOPED=1), prefer the env var
# passed through from Phase A so both phases share the same startedAt.
STARTED_AT="${SQUID_UPGRADE_STARTED_AT:-$(date -u +"%Y-%m-%dT%H:%M:%SZ")}"

# ── Structured event log (B1, 1.5.0) ─────────────────────────────────────────
# Append-only JSONL log of every key transition in an upgrade. Server reads
# it via Capabilities RPC every 2s and streams to the UI task activity log
# (B3) — operator sees real-time progress through Phase A + Phase B instead
# of the current "go silent for 20 seconds while scope restarts" gap.
#
# JSONL (one JSON object per line) chosen over a JSON array inside the main
# status file because:
#   • Append-only → trivial in bash: `echo '{...}' >> file`.
#   • No read-merge-write race (write_status already atomic via mv; events
#     file is pure append and never competing with writers).
#   • No jq dependency (minimal systemd containers don't ship jq).
#   • Natural pairing with log-streaming semantics on the server side.
#
# File: /var/lib/squid-tentacle/upgrade-events.jsonl
#   • Truncated in Phase A only (scope phase continues appending).
#   • Max 50 events per run (hard cap — if we somehow exceed, something
#     is looping pathologically and we stop logging to avoid disk fill).
EVENTS_FILE="$STATUS_DIR/upgrade-events.jsonl"
EVENTS_MAX=50

# Phase A (first invocation) truncates so stale events from a PREVIOUS
# upgrade attempt don't pollute this run's event stream. Phase B keeps
# the file intact so its own events append to Phase A's.
#
# Direct truncate (no sudo) — the file is either:
#   (a) new, created by the `>` redirect as $SERVICE_USER (Phase A runs
#       as the tentacle service user), OR
#   (b) existing, already owned by $SERVICE_USER (either from a prior run
#       where emit_event's `>>` append created it, or from the install
#       script pre-creating $STATE_DIR with service-user ownership).
#
# The old code used `sudo tee` + `sudo chown`, but neither `/usr/bin/tee`
# nor `/bin/chown .../upgrade-events.jsonl` are in the sudoers allowlist
# — both calls failed silently, `|| true` swallowed the error, and the
# file was NEVER truncated. Events accumulated across runs until the
# EVENTS_MAX=50 cap fired, then every subsequent emit_event became a
# no-op. Observationally: after N upgrades the UI event timeline froze
# mid-upgrade at whatever event pushed the count past 50.
if [ -z "${SQUID_UPGRADE_SCOPED:-}" ]; then
  mkdir -p "$STATUS_DIR" 2>/dev/null || true
  : > "$EVENTS_FILE" 2>/dev/null || true
fi

# emit_event — append one structured event. Arguments:
#   $1 = phase       "A" | "B"
#   $2 = kind        short tag e.g. "start", "method-try", "scope-exec"
#   $3 = msg         human-readable; special chars (quotes, \) stripped
#                    to keep the JSON parser-friendly without a true
#                    escaper (we don't have one without jq).
#
# Event format:
#   {"t":"2026-04-22T02:57:04Z","phase":"A","kind":"method-try","msg":"apt: update"}
emit_event() {
  local phase="$1" kind="$2" msg="${3:-}"
  local now
  now=$(date -u +"%Y-%m-%dT%H:%M:%SZ")

  # Terminal-state events ALWAYS emit regardless of cap. These are the
  # events operators MUST see for diagnosis — losing one because we hit
  # the cap on the worst-case path (apt fail → yum fail → tarball fail
  # → rollback fail) would strand the operator with no record of the
  # critical final state. The list here must stay in sync with
  # UPGRADE_EVENTS_TERMINAL_KINDS in SquidWeb (the FE uses the same
  # set to stop polling once a terminal event arrives). Pinned by
  # Script_EmitEvent_TerminalEventsBypassCap.
  local is_terminal=0
  case "$kind" in
    success|rollback-ok|rollback-fail|rollback-critical-failed|method-exhausted|restart-fail|healthz-fail)
      is_terminal=1
      ;;
  esac

  # Cap: don't allow a runaway loop to fill the disk. Terminal events
  # bypass so the operator-visible narrative always reaches a conclusion.
  if [ "$is_terminal" -eq 0 ]; then
    local line_count=0
    if [ -f "$EVENTS_FILE" ]; then
      line_count=$(wc -l < "$EVENTS_FILE" 2>/dev/null || echo 0)
    fi
    if [ "$line_count" -ge "$EVENTS_MAX" ]; then
      return 0
    fi
  fi

  # Minimal JSON-safe escaping: drop quotes and backslashes from msg. Not
  # a general JSON escaper, but events originate from our own echo strings
  # (version numbers, method names, exit codes) — controlled alphabet.
  local safe_msg
  safe_msg=$(printf '%s' "$msg" | tr -d '"\\')

  # Append via tee so one invocation both writes and handles permission
  # (running as squid-tentacle → file owned by squid-tentacle → no sudo
  # needed. If an earlier bug left root ownership, echo-append fails
  # silently — acceptable since events are advisory).
  printf '{"t":"%s","phase":"%s","kind":"%s","msg":"%s"}\n' \
    "$now" "$phase" "$kind" "$safe_msg" \
    >> "$EVENTS_FILE" 2>/dev/null || true
}

# ── systemd version probe (v239+ for --scope --collect) ──────────────────────
SYSTEMD_VERSION=$(systemctl --version 2>/dev/null | head -1 | awk '{print $2}' | grep -oE '^[0-9]+' || echo 0)
if [ "${SYSTEMD_VERSION:-0}" -lt 239 ]; then
  echo "::error:: systemd v239+ required for transient scope support (this host has v$SYSTEMD_VERSION)."
  exit 12
fi

# ── Idempotency guard (Phase A only) ────────────────────────────────────────
# The flock is BYPASSED during Phase B (SQUID_UPGRADE_SCOPED=1). Reason:
# Phase A does `exec sudo systemd-run --scope ... bash scoped.sh`. Bash exec
# replaces itself with sudo — sudo inherits the lock file descriptor and
# holds it OPEN (closed only when sudo exits, which happens AFTER systemd-run
# returns, which happens AFTER the scope body completes). So during Phase B
# in-scope, the lock is still visibly "held" on the same host. If Phase B
# also calls `flock -n` on the same file, it fails and exits 0 as a no-op
# — stranding the upgrade mid-flight (IN_PROGRESS forever, no service
# restart, no version swap). Discovered in 1.4.3 end-to-end verification;
# the bug had been latent since Phase 1 was shipped. Phase B is trivially
# the only instance (systemd-run creates exactly one scope); it doesn't
# need the idempotency guard.
if [ -z "${SQUID_UPGRADE_SCOPED:-}" ]; then
  # Ensure lock dir exists (fresh installs that pre-date the post-Phase-2-Part-2
  # install-tentacle.sh may not have created it yet). sudoers allows this via
  # `sudo mkdir -p /var/lib/squid-tentacle` — if the rule isn't there we
  # swallow the failure and the subsequent `touch` surfaces a clearer error.
  sudo mkdir -p "$STATUS_DIR" 2>/dev/null || true

  # Open read-only for flock. flock works on read-only fds, so this succeeds
  # even if a stray root-owned lock file blocks our write. The touch-if-missing
  # creates the file the FIRST time (while the parent dir is squid-tentacle-
  # owned, the file inherits our ownership).
  [ -f "$LOCK_FILE" ] || touch "$LOCK_FILE"
  exec {LOCK_FD}< "$LOCK_FILE"

  if ! flock -n "$LOCK_FD"; then
    # NOTE: the in-flight upgrade on this host might be targeting a
    # DIFFERENT version than $TARGET_VERSION — since 1.6.x the lock file
    # is host-scoped, not version-scoped (see LOCK_FILE comment). We
    # intentionally don't claim it's the SAME version here.
    echo "An upgrade is already in progress on this host (flock held on $LOCK_FILE) — this delivery (target $TARGET_VERSION) is a no-op."
    exit 0
  fi
fi

echo "=== Squid Tentacle upgrade ==="
echo "Target version : $TARGET_VERSION"
echo "Architecture   : $RID"
echo "Install dir    : $INSTALL_DIR"
echo "Service        : $SERVICE_NAME"
echo "systemd version: $SYSTEMD_VERSION"

# ── Stage directory + cleanup trap ──────────────────────────────────────────
STAGE=$(mktemp -d -t squid-tentacle-upgrade-XXXXXX)

cleanup() {
    local ec=$?
    [ -n "${STAGE:-}" ] && [ -d "$STAGE" ] && rm -rf "$STAGE"
    exit $ec
}
trap cleanup EXIT

# ══════════════════════════════════════════════════════════════════════════════
# PHASE A: Pre-scope work — runs in tentacle cgroup, Halibut sees all logs.
# ══════════════════════════════════════════════════════════════════════════════

if [ -z "${SQUID_UPGRADE_SCOPED:-}" ]; then

  # State the dispatch fills in. INSTALL_OK is the truth source for "did
  # SOME method succeed". INSTALL_METHOD records which one for the scope
  # phase to branch on. OLD_VERSION_* are recorded by apt/yum methods so
  # the operator-visible status detail can mention what to downgrade to.
  INSTALL_OK=0
  INSTALL_METHOD=""
  OLD_VERSION_APT=""
  OLD_VERSION_RPM=""

  write_status "IN_PROGRESS" "Selecting upgrade method"
  emit_event A start "Upgrade to $TARGET_VERSION starting"

  # ── Pre-upgrade baseline (C5, 1.5.x) ─────────────────────────────────────
  # Snapshot the agent's current version + healthz status BEFORE we touch
  # anything. Used in Phase B's post-restart decision matrix:
  #
  #   baseline=OK   + post=OK   → success (happy path, expected)
  #   baseline=OK   + post=FAIL → THE NEW VERSION BROKE IT — auto-rollback
  #                                makes sense (Phase 3 C1+C2 will wire this)
  #   baseline=FAIL + post=FAIL → broken before AND after → don't blame the
  #                                upgrade; status detail mentions baseline
  #                                was already failing so operator doesn't
  #                                chase a phantom regression
  #   baseline=FAIL + post=OK   → upgrade FIXED the agent (lucky path)
  #
  # The baseline is propagated through to Phase B via env vars, same
  # mechanism as STARTED_AT (A2). Recorded as an event so operators see
  # the pre-upgrade state in the timeline.
  BASELINE_VERSION=$(timeout 5 "$INSTALL_DIR/squid-tentacle" version </dev/null 2>/dev/null | head -1 || echo "unknown")
  if command -v curl >/dev/null 2>&1 && curl -fsS --max-time 5 "$HEALTHCHECK_URL" >/dev/null 2>&1; then
    BASELINE_HEALTHZ="OK"
  else
    BASELINE_HEALTHZ="FAIL"
  fi
  emit_event A baseline "Pre-upgrade baseline: version=$BASELINE_VERSION healthz=$BASELINE_HEALTHZ"

  # ── Pre-flight: disk space (applies to ALL methods) ──────────────────────
  require_free_mb() {
    local path="$1" min_mb="$2" label="$3"
    local avail_kb
    avail_kb=$(df -P -k "$path" 2>/dev/null | awk 'NR==2 {print $4}')
    if [ -z "$avail_kb" ]; then
      echo "::warning:: Could not determine free space on $label ($path) — skipping disk pre-check"
      return 0
    fi
    local avail_mb=$((avail_kb / 1024))
    if [ "$avail_mb" -lt "$min_mb" ]; then
      echo "::error:: Insufficient disk on $label ($path): $avail_mb MB free, need $min_mb MB"
      write_status "FAILED" "Insufficient disk on $label: $avail_mb MB free, need $min_mb MB"
      exit 5
    fi
  }
  require_free_mb "$STAGE" 500 "/tmp staging"
  require_free_mb "$(dirname "$INSTALL_DIR")" 500 "install directory"
  emit_event A disk-precheck-pass "Disk space sufficient (>=500MB on /tmp and install dir)"

  # ── Layout detection (blue-green) ────────────────────────────────────────
  # A versioned install selects its active version via the `current` symlink
  # ({INSTALL_DIR}/current -> versions/<v>). Upgrades of a versioned install MUST
  # go through the blue-green tarball path: extract the new version into
  # versions/<target> and atomically repoint `current`, NEVER touching the
  # running version's directory — so any failure leaves the old version intact
  # and instantly restorable. apt/yum write flat files and would orphan the
  # pointer, so they are skipped when versioned. Flat installs (no `current`
  # symlink) keep today's behaviour unchanged.
  IS_VERSIONED=0
  OLD_VER_TARGET=""
  if [ -L "$INSTALL_DIR/current" ]; then
    IS_VERSIONED=1
    OLD_VER_TARGET=$(readlink -f "$INSTALL_DIR/current" 2>/dev/null || true)
    emit_event A versioned-detected "Versioned layout; current -> ${OLD_VER_TARGET:-unknown}"
  fi

  # ── Method dispatch (apt → yum → tarball-marker, server-injected) ────────
  # Each snippet's contract: short-circuit when INSTALL_OK=1 (a higher-
  # priority method already succeeded), otherwise probe the host and either
  # install + set INSTALL_OK=1 or fall through silently.
  #
  # Versioned installs bypass the package-manager methods entirely and use the
  # inline tarball path below — apt/yum would write flat files and break the
  # `current` pointer. DOWNLOAD_URL is a top-level template var, so the inline
  # tarball block has everything it needs without the injected marker.
  if [ "$IS_VERSIONED" = "1" ]; then
    INSTALL_METHOD="tarball"
  else
{{INSTALL_METHODS}}
  fi

  # ── Tarball install (only when no package-manager method matched) ────────
  # Kept inline (not in the INSTALL_METHODS placeholder block) because the
  # curl / SHA / extract logic is ~80 lines we don't want in C# string-builders.
  # The TarballUpgradeMethod marker above flipped INSTALL_METHOD=tarball
  # without setting INSTALL_OK — this block is what actually does the work.
  if [ "$INSTALL_METHOD" = "tarball" ] && [ "$INSTALL_OK" != "1" ]; then
    echo "[upgrade-method:tarball] Pre-flight: probing $DOWNLOAD_URL"

    # HEAD probe with retries. GitHub Releases from certain regions
    # (notably CN behind slow cross-border routes) routinely exceeds 10s
    # for a single handshake. --retry 2 + --retry-all-errors covers TCP
    # reset, DNS hiccup, and transient 5xx without false-positive exit 6.
    # --connect-timeout is separate from --max-time: connect caps the TLS
    # handshake specifically, max-time caps the whole operation.
    # Operator can override the URL base via
    # SQUID_TARGET_LINUX_TENTACLE_DOWNLOAD_BASE_URL for air-gap / mirror
    # scenarios — if they're hitting this line from China, pointing the
    # env var at a CN mirror fixes it permanently.
    if ! curl -fsSI --connect-timeout 15 --max-time 30 \
               --retry 2 --retry-delay 5 --retry-all-errors \
               "$DOWNLOAD_URL" >/dev/null 2>&1; then
      echo "::error:: Target tarball not reachable after 2 retries: $DOWNLOAD_URL"
      echo "::error:: Likely causes:"
      echo "  1. GitHub Releases is slow from this region (China → try again, or configure APT repo to use squid.solarifyai.com)"
      echo "  2. Tarball isn't published yet (recent tag — wait 1-2 min for build-publish-linux-tentacle.yml to finish)"
      echo "  3. Firewall blocks github.com (check outbound HTTPS egress)"
      echo "  4. For an air-gapped mirror, set SQUID_TARGET_LINUX_TENTACLE_DOWNLOAD_BASE_URL on the server pod"
      write_status "FAILED" "Target tarball not reachable after retries: $DOWNLOAD_URL"
      exit 6
    fi

    ARCHIVE="$STAGE/tentacle.tar.gz"
    echo "[upgrade-method:tarball] Downloading $DOWNLOAD_URL ..."
    # --max-time 300 (was 120): cross-border ~65MB download can hit 2-3 min
    # from CN at peak hours. 5 min is a generous budget that still fails
    # loudly for true network blackholes.
    # --progress-bar renders one line of ######## so operators watching
    # `journalctl -u squid-tentacle -f` can distinguish "download in
    # progress, just slow" from "hung forever".
    curl -fL --progress-bar --connect-timeout 15 \
         --retry 3 --retry-delay 5 --retry-all-errors \
         --max-time 300 "$DOWNLOAD_URL" -o "$ARCHIVE" || {
      echo "::error:: Download failed from $DOWNLOAD_URL"
      write_status "FAILED" "Download failed"
      exit 2
    }

    # Opportunistic SHA256 fetch — turns integrity-checking on automatically
    # the day the release pipeline starts publishing per-version .sha256.
    if [ -z "$EXPECTED_SHA256" ] && command -v curl >/dev/null 2>&1; then
      SHA_URL="${DOWNLOAD_URL}.sha256"
      FETCHED_SHA=$(curl -fsSL --max-time 10 "$SHA_URL" 2>/dev/null | awk '{print $1}' | tr -d '[:space:]' || true)
      if [ -n "$FETCHED_SHA" ] && echo "$FETCHED_SHA" | grep -qE '^[0-9a-fA-F]{64}$'; then
        EXPECTED_SHA256="$FETCHED_SHA"
        echo "[upgrade-method:tarball] Fetched expected SHA256 from $SHA_URL"
      else
        echo "::info:: No valid .sha256 companion at $SHA_URL — skipping integrity check"
      fi
    fi

    if [ -n "$EXPECTED_SHA256" ]; then
      ACTUAL_SHA256=$(sha256sum "$ARCHIVE" | awk '{print $1}')
      if [ "$ACTUAL_SHA256" != "$EXPECTED_SHA256" ]; then
        echo "::error:: SHA256 mismatch. Expected $EXPECTED_SHA256, got $ACTUAL_SHA256"
        write_status "FAILED" "SHA256 mismatch"
        exit 7
      fi
      echo "[upgrade-method:tarball] SHA256 verified: $ACTUAL_SHA256"
    fi

    EXTRACT="$STAGE/extract"
    mkdir -p "$EXTRACT"
    tar xzf "$ARCHIVE" -C "$EXTRACT"

    NEW_BIN="$EXTRACT/Squid.Tentacle"
    [ -f "$NEW_BIN" ] || { echo "::error:: Extracted archive missing Squid.Tentacle binary"; write_status "FAILED" "Missing binary after extraction"; exit 3; }
    chmod +x "$NEW_BIN"

    if command -v ldd >/dev/null 2>&1; then
      if ldd "$NEW_BIN" 2>&1 | grep -i "not found\|version.*not found" | head -3 | grep -q . ; then
        echo "::error:: New binary has unresolved library dependencies (likely glibc mismatch):"
        ldd "$NEW_BIN" 2>&1 | grep -i "not found\|version.*not found"
        write_status "FAILED" "Binary failed libc/glibc compat check"
        exit 8
      fi
    fi

    # Version probe — use the `version` subcommand (added in the same
    # Phase 2 Part 2 follow-up commit that added VersionCommand.cs).
    # DO NOT use `--version` here: the CLI's CommandResolver treats any
    # arg starting with `-` as a config flag and falls through to
    # RunCommand, which starts the agent and never exits — bash would
    # hang forever waiting for the process. `version` is a proper
    # subcommand that prints + exits 0.
    #
    # --max-time via `timeout` guards against OLD tentacle binaries that
    # predate VersionCommand: for those, `version` is an unknown verb,
    # resolver returns exit 1, our fallback warning fires.
    PROBED_VERSION=$(timeout 5 "$NEW_BIN" version 2>/dev/null | head -1 || true)
    if [ -n "$PROBED_VERSION" ]; then
      echo "[upgrade-method:tarball] Probed version: $PROBED_VERSION"
      if [ "$PROBED_VERSION" != "$TARGET_VERSION" ]; then
        echo "::warning:: New binary reports $PROBED_VERSION but target was $TARGET_VERSION. Continuing anyway; Phase B version-verify catches mismatch after swap."
      fi
    else
      echo "::warning:: New binary did not respond to 'version' subcommand. Continuing anyway."
    fi

    INSTALL_OK=1
    echo "[upgrade-method:tarball] Tarball downloaded + verified at $EXTRACT"
  fi

  # ── Bail if no method worked ────────────────────────────────────────────────
  if [ "$INSTALL_OK" != "1" ]; then
    echo "::error:: No upgrade method succeeded. Tried: apt, yum, tarball."
    emit_event A method-exhausted "All install methods failed (apt+yum skipped or errored; tarball download failed)"
    write_status "FAILED" "No upgrade method succeeded — apt/yum repos not configured AND tarball download failed"
    exit 14
  fi

  echo "[upgrade] Method selected: $INSTALL_METHOD"
  emit_event A method-selected "Method: $INSTALL_METHOD"

  # ── SCOPE DETACH ─────────────────────────────────────────────────────────
  # Re-exec self in a transient systemd scope so the upcoming `systemctl
  # restart squid-tentacle` doesn't kill us along with the tentacle service.
  # Halibut connection dies here (expected); the next health check reads
  # /var/lib/squid-tentacle/last-upgrade.json for the final outcome.
  # Declare this script detached from the agent's lifecycle. The tracked process (this PID,
  # which becomes `sudo` after the exec below) stays alive in the agent cgroup until Phase B
  # finishes, and Phase B restarts the agent: without this marker the agent's graceful drain
  # would wait for us while we wait for the restart. The agent skips marked scripts in its
  # drain (neither waits for nor kills them). Name pinned by LocalScriptService.DrainExemptMarkerFileName.
  : > "$PWD/.squid-drain-exempt" 2>/dev/null || true

  SCOPED_SCRIPT="/tmp/squid-upgrade-scoped-$$-$(date +%s).sh"
  cp "$0" "$SCOPED_SCRIPT"
  chmod +x "$SCOPED_SCRIPT"

  # The Tentacle's own proxy settings, validated (a safe charset, known names only), travel to the root scope of a legacy host so the
  # refresh can persist them: sudo scrubs the environment, and the root-owned tarball download needs the same proxy this agent uses.
  SQUID_UPGRADE_PROXY_ENV=""
  for proxy_var in http_proxy https_proxy HTTP_PROXY HTTPS_PROXY no_proxy NO_PROXY all_proxy ALL_PROXY; do
    proxy_value="${!proxy_var-}"
    case "$proxy_value" in ''|*[!A-Za-z0-9._:/@,%-]*) continue ;; esac
    SQUID_UPGRADE_PROXY_ENV="${SQUID_UPGRADE_PROXY_ENV:+$SQUID_UPGRADE_PROXY_ENV }$proxy_var=$proxy_value"
  done

  # The scope hand-off is NOT an `exec` any more: after an exec the shell is gone, so a hand-off that sudo or the helper REFUSED
  # (exit status 1/64/65/66/69, nothing ran) could never write FAILED and the status stayed IN_PROGRESS until the server's
  # timeout. The shell now waits for the scope, which is exactly as long-lived as the exec'd sudo was. `trap - EXIT` keeps what
  # the exec kept: the stage dir is the scope's (Phase B extracts from it), so this shell must not delete it on the way out.
  # The scope's own exit status is passed through. A non-zero status that left the status file at IN_PROGRESS means the scope
  # never reported (refused, or died before writing a terminal status): that is the FAILED we write here.
  finish_scope_handoff() {
    local rc="$1" what="$2"

    [ "$rc" != "0" ] || exit 0

    if grep -q '"status": "IN_PROGRESS"' "$STATUS_FILE" 2>/dev/null; then
      echo "::error:: Failed to spawn scope for upgrade handoff ($what exited $rc)."
      write_status "FAILED" "$what failed to launch (exit $rc)"
      exit 13
    fi

    exit "$rc"
  }

  # Privilege layout of THIS host. Hosts on the least-privilege layout (installer 1.10+, or refreshed
  # by an earlier in-UI upgrade) grant the service user only root-owned helpers: the scope then runs AS
  # THE SERVICE USER and every root operation goes through the upgrade-priv helper. Older hosts still
  # have the legacy `sudo systemd-run *` rule: the scope runs as root for this one upgrade and, as its
  # first step, rewrites the host onto the least-privilege layout (refresh_privilege_layout below).
  if [ -x "$UPGRADE_PRIV_HELPER" ] && sudo -n "$UPGRADE_PRIV_HELPER" ping >/dev/null 2>&1; then
    # Env travels INSIDE the scoped copy (quoted with %q): the helper deliberately accepts no
    # caller-chosen environment, only a unit name and the caller's own script.
    {
      head -n 1 "$0"
      printf 'export SQUID_UPGRADE_SCOPED=1\n'
      printf 'export SQUID_UPGRADE_STARTED_AT=%q\n' "$STARTED_AT"
      printf 'export SQUID_UPGRADE_BASELINE_VERSION=%q\n' "$BASELINE_VERSION"
      printf 'export SQUID_UPGRADE_BASELINE_HEALTHZ=%q\n' "$BASELINE_HEALTHZ"
      printf 'export SQUID_UPGRADE_ROLLBACK_SNAPSHOT=%q\n' "${SQUID_UPGRADE_ROLLBACK_SNAPSHOT:-}"
      printf 'export SQUID_UPGRADE_KEEP_VERSIONS=%q\n' "${SQUID_UPGRADE_KEEP_VERSIONS:-3}"
      for scope_var in TARGET_VERSION INSTALL_DIR SERVICE_NAME SERVICE_USER HEALTHCHECK_URL STAGE EXTRACT STATUS_FILE STATUS_DIR LOCK_FILE INSTALL_METHOD OLD_VERSION_APT OLD_VERSION_RPM IS_VERSIONED OLD_VER_TARGET; do
        printf 'export %s=%q\n' "$scope_var" "${!scope_var-}"
      done
      tail -n +2 "$0"
    } > "$SCOPED_SCRIPT"

    echo "Detaching to systemd scope for service restart (logs continue in /var/log/squid-tentacle-upgrade.log)..."
    emit_event A scope-exec "Detaching to systemd scope for service restart"
    trap - EXIT
    scope_rc=0
    sudo -n "$UPGRADE_PRIV_HELPER" scope-run "squid-upgrade-$TARGET_VERSION-$$" "$SCOPED_SCRIPT" || scope_rc=$?
    finish_scope_handoff "$scope_rc" "upgrade-priv scope-run"
  fi

  echo "Detaching to systemd scope for service restart (logs continue in /var/log/squid-tentacle-upgrade.log)..."
  emit_event A scope-exec "Detaching to systemd scope for service restart"
  trap - EXIT
  scope_rc=0
  sudo systemd-run --scope --collect --quiet \
    --unit="squid-upgrade-$TARGET_VERSION-$$" \
    --setenv=SQUID_UPGRADE_SCOPED=1 \
    --setenv=SQUID_UPGRADE_STARTED_AT="$STARTED_AT" \
    --setenv=SQUID_UPGRADE_BASELINE_VERSION="$BASELINE_VERSION" \
    --setenv=SQUID_UPGRADE_BASELINE_HEALTHZ="$BASELINE_HEALTHZ" \
    --setenv=SQUID_UPGRADE_ROLLBACK_SNAPSHOT="${SQUID_UPGRADE_ROLLBACK_SNAPSHOT:-}" \
    --setenv=TARGET_VERSION="$TARGET_VERSION" \
    --setenv=INSTALL_DIR="$INSTALL_DIR" \
    --setenv=SERVICE_NAME="$SERVICE_NAME" \
    --setenv=SERVICE_USER="$SERVICE_USER" \
    --setenv=HEALTHCHECK_URL="$HEALTHCHECK_URL" \
    --setenv=STAGE="$STAGE" \
    --setenv=EXTRACT="${EXTRACT:-}" \
    --setenv=STATUS_FILE="$STATUS_FILE" \
    --setenv=STATUS_DIR="$STATUS_DIR" \
    --setenv=LOCK_FILE="$LOCK_FILE" \
    --setenv=INSTALL_METHOD="$INSTALL_METHOD" \
    --setenv=OLD_VERSION_APT="$OLD_VERSION_APT" \
    --setenv=OLD_VERSION_RPM="$OLD_VERSION_RPM" \
    --setenv=IS_VERSIONED="$IS_VERSIONED" \
    --setenv=OLD_VER_TARGET="$OLD_VER_TARGET" \
    --setenv=SQUID_UPGRADE_KEEP_VERSIONS="${SQUID_UPGRADE_KEEP_VERSIONS:-3}" \
    --setenv=SQUID_UPGRADE_PROXY_ENV="$SQUID_UPGRADE_PROXY_ENV" \
    bash "$SCOPED_SCRIPT" || scope_rc=$?
  finish_scope_handoff "$scope_rc" "systemd-run --scope"
fi

# ══════════════════════════════════════════════════════════════════════════════
# PHASE B: Post-scope — runs in transient scope, OUTSIDE tentacle cgroup.
# ══════════════════════════════════════════════════════════════════════════════

LOG_FILE="/var/log/squid-tentacle-upgrade.log"

# B4 (1.6.0): truncate the log at the start of each Phase B so the server-
# exposed copy only contains THIS run's output (not concatenated history
# from months of upgrades). Server reads via CapabilitiesService and
# exposes through /api/machine/{id}/upgrade-log for operator debugging.
# Operators who need historical logs can still SSH to the agent — the
# journal records everything. Tee creates the file fresh if missing.
# Two privilege layouts (decided in Phase A, see "Privilege layout of THIS host"):
#   root   - legacy host: the scope was started by `sudo systemd-run` and runs as root. `sudo` below is a
#            no-op, and the FIRST step rewrites the host onto the least-privilege layout.
#   helper - least-privilege host: the scope runs AS THE SERVICE USER; the few operations that need root
#            go through the root-owned upgrade-priv helper (fixed verbs, validated arguments).
PHASE_B_AS_ROOT=0
if [ "$(id -u)" = "0" ]; then PHASE_B_AS_ROOT=1; fi

if [ "$PHASE_B_AS_ROOT" = "1" ]; then
  sudo : > "$LOG_FILE" 2>/dev/null || sudo truncate -s 0 "$LOG_FILE" 2>/dev/null || true
  sudo touch "$LOG_FILE" 2>/dev/null || true
  sudo chmod 644 "$LOG_FILE" 2>/dev/null || true
  exec > >(sudo tee -a "$LOG_FILE") 2>&1
else
  sudo -n "$UPGRADE_PRIV_HELPER" prepare-log 2>/dev/null || true
  exec > >(tee -a "$LOG_FILE") 2>&1
fi

echo "=== In scope: continuing upgrade to $TARGET_VERSION (method=$INSTALL_METHOD) at $(date -u +%FT%TZ) ==="

BAK_DIR="${INSTALL_DIR}.bak"

# ── Privilege layout refresh (legacy hosts only) ──────────────────────────────
# Hosts installed before the least-privilege layout carry a sudoers file that lets the service user run
# `systemd-run ... *` (any command as root) and wildcard apt/dpkg/dnf/mv rules, and a service-owned
# rollback dir feeding a root dpkg. This upgrade is the last one that needs them: as root, write the
# upgrade-priv helper and the wildcard-free sudoers file (both byte-identical to the installer's, pinned by
# tests), verify sudo really grants the helper before keeping the new file, drop the untrusted legacy
# rollback dir and the standalone package-install helper (package installation is now granted only through
# the upgrade-priv verb), and re-take the apt rollback snapshot as root from the signed repo. Best effort:
# on any failure the old layout simply stays and the next upgrade retries.
install_root_file() {
  install -d -o 0 -g 0 -m 0755 "$(dirname "$1")" && cat > "$1.tmp" && chown 0:0 "$1.tmp" && chmod 0755 "$1.tmp" && mv -f "$1.tmp" "$1"
}

# The helper layout's scope drops the service user's supplementary groups with setpriv (util-linux). A host
# without it keeps the legacy layout, which still upgrades.
have_setpriv() { command -v setpriv >/dev/null 2>&1; }

# Writes, ROOT-ONLY, what the root-run tarball download of the upgrade-priv helper cannot learn by itself: the server's mirror and the
# Tentacle's proxy. The dir is root-owned and not writable by anyone else (unlike /etc/squid-tentacle, which the service user owns), so
# nothing the service user does can steer root's download. Values are validated exactly as the helper validates them, so a value it
# would reject is never persisted. Best effort: nothing here can fail the upgrade.
write_conf_file() {
  printf '%s\n' "$2" > "$1.tmp" && chown 0:0 "$1.tmp" && chmod 0644 "$1.tmp" && mv -f "$1.tmp" "$1"
}

persist_upgrade_config() {
  local conf_dir="/etc/squid-tentacle-upgrade"
  local base="${DOWNLOAD_BASE_URL_OVERRIDE%/}"
  local proxy_lines="" token key value

  case "$base" in https://*|http://*) ;; *) base="" ;; esac
  case "$base" in *[!A-Za-z0-9._:/-]*) base="" ;; esac

  for token in ${SQUID_UPGRADE_PROXY_ENV:-}; do
    key=${token%%=*}
    value=${token#*=}
    case "$key" in http_proxy|https_proxy|HTTP_PROXY|HTTPS_PROXY|no_proxy|NO_PROXY|all_proxy|ALL_PROXY) ;; *) continue ;; esac
    case "$value" in ''|*[!A-Za-z0-9._:/@,%-]*) continue ;; esac
    proxy_lines="${proxy_lines}${key}=${value}"$'\n'
  done

  [ -n "$base$proxy_lines" ] || return 0

  install -d -o 0 -g 0 -m 0755 "$conf_dir" && chown 0:0 "$conf_dir" && chmod 0755 "$conf_dir" || return 0
  [ -z "$base" ] || write_conf_file "$conf_dir/download-base-url" "$base" || true
  [ -z "$proxy_lines" ] || write_conf_file "$conf_dir/proxy.env" "${proxy_lines%$'\n'}" || true
}

# Undo what a refresh that did not complete wrote: the upgrade-priv helper it installed must not stay behind next to the
# sudoers file the host is back to (the apt/dnf paths decide by what sudo grants, but a stray root helper is still noise
# nobody asked for). A helper that was there BEFORE the refresh is put back byte for byte.
restore_pre_refresh_helper() {
  local priv_backup="$UPGRADE_PRIV_HELPER.pre-refresh"

  if [ -e "$priv_backup" ]; then mv -f "$priv_backup" "$UPGRADE_PRIV_HELPER"; else rm -f "$UPGRADE_PRIV_HELPER"; fi
}

# Returns 0 ONLY when the host really was moved. Every other outcome (a missing prerequisite included) returns 1 and
# leaves the host exactly as it was: the caller announces a refresh and replaces the apt rollback snapshot only on 0.
refresh_privilege_layout() {
  local sudoers_file="/etc/sudoers.d/squid-tentacle-upgrade"
  local backup="$sudoers_file.pre-refresh"
  local priv_backup="$UPGRADE_PRIV_HELPER.pre-refresh"

  if ! have_setpriv; then
    echo "::warning:: setpriv (util-linux) not found: keeping the legacy sudoers layout (the least-privilege scope needs it to drop root's groups)."
    return 1
  fi

  getent passwd "$SERVICE_USER" >/dev/null 2>&1 || return 1
  [ -d /etc/sudoers.d ] && command -v visudo >/dev/null 2>&1 || return 1

  [ ! -e "$UPGRADE_PRIV_HELPER" ] || cp -p "$UPGRADE_PRIV_HELPER" "$priv_backup"
  install_root_file "$UPGRADE_PRIV_HELPER" <<'SQUID_UPGRADE_PRIV_EOF'
{{UPGRADE_PRIV_BODY}}
SQUID_UPGRADE_PRIV_EOF
  [ "$?" = "0" ] || { restore_pre_refresh_helper; return 1; }

  cat > "$sudoers_file.new" <<'SQUID_SUDOERS_EOF'
{{SUDOERS_BODY}}
SQUID_SUDOERS_EOF
  [ "$?" = "0" ] || { rm -f "$sudoers_file.new"; restore_pre_refresh_helper; return 1; }
  sed -i.sed-bak -e "s|\${SERVICE_USER}|$SERVICE_USER|g" -e "s|\${STATE_DIR}|$STATUS_DIR|g" \
    -e "s|\${UPGRADE_PRIV_HELPER}|$UPGRADE_PRIV_HELPER|g" "$sudoers_file.new"
  rm -f "$sudoers_file.new.sed-bak"

  if ! visudo -c -f "$sudoers_file.new" >/dev/null 2>&1; then
    rm -f "$sudoers_file.new"
    restore_pre_refresh_helper
    return 1
  fi

  chmod 440 "$sudoers_file.new"
  [ ! -f "$sudoers_file" ] || cp -p "$sudoers_file" "$backup"
  mv -f "$sudoers_file.new" "$sudoers_file"

  # visudo proves the file parses, not that sudo grants the helper: ask sudo as the service user.
  if ! su -s /bin/sh "$SERVICE_USER" -c "sudo -n $UPGRADE_PRIV_HELPER ping" </dev/null >/dev/null 2>&1; then
    if [ -f "$backup" ]; then mv -f "$backup" "$sudoers_file"; else rm -f "$sudoers_file"; fi
    restore_pre_refresh_helper
    return 1
  fi

  rm -f "$backup" "$priv_backup"
  rm -f "$PACKAGE_INSTALL_HELPER"
  persist_upgrade_config || true
  rm -rf "$STATUS_DIR/rollback"
}

if [ "$PHASE_B_AS_ROOT" = "1" ]; then
  if refresh_privilege_layout; then
    emit_event B privilege-layout-refreshed "Host moved to the least-privilege sudoers layout (root-owned helpers, no wildcard rules)"
    if [ "$INSTALL_METHOD" = "apt" ] && [ "$OLD_VERSION_APT" != "<none>" ] && [ -n "${SQUID_UPGRADE_ROLLBACK_SNAPSHOT:-}" ]; then
      # The Phase A snapshot was written by the service user: replace it with a root-taken, checksummed one.
      SQUID_UPGRADE_ROLLBACK_SNAPSHOT=$("$UPGRADE_PRIV_HELPER" snapshot-apt "$OLD_VERSION_APT" 2>/dev/null | sed -n 's/^snapshot=//p' || true)
    fi
  else
    echo "::warning:: Could not move this host to the least-privilege sudoers layout (will retry on the next upgrade)."
    emit_event B privilege-layout-skipped "Least-privilege sudoers layout not installed; legacy rules remain"
  fi
fi

# How to run the operations that need root. Empty = legacy host whose refresh failed: the old sudo rules
# (as before). root + helper = this scope is root (legacy start) and refreshed the host: run the helper
# directly. helper = least-privilege host: through the one sudo grant.
PRIV_MODE=none
if [ -x "$UPGRADE_PRIV_HELPER" ]; then
  if [ "$PHASE_B_AS_ROOT" = "1" ]; then PRIV_MODE=direct; else PRIV_MODE=sudo; fi
fi

# Run an upgrade-priv verb; 127 when this host has no helper (legacy host whose refresh failed).
run_priv() {
  case "$PRIV_MODE" in
    direct) "$UPGRADE_PRIV_HELPER" "$@" ;;
    sudo) sudo -n "$UPGRADE_PRIV_HELPER" "$@" ;;
    *) return 127 ;;
  esac
}

# systemctl verbs that need root, as a command prefix (timeout cannot run a function). Root scope: plain
# sudo (a no-op as root). Least-privilege scope: the helper's `service` verb (unit name validated there).
# Never an empty array: bash < 4.4 (RHEL 7) aborts on "${empty[@]}" under set -u.
if [ "$PHASE_B_AS_ROOT" = "1" ]; then SVCCTL=(sudo systemctl); else SVCCTL=(sudo -n "$UPGRADE_PRIV_HELPER" service); fi

# ── Conditional swap ──────────────────────────────────────────────────────
# Versioned (blue-green): extract the new version into versions/<target> and
# atomically repoint `current`; the running version directory is NEVER touched,
# so any failure here or below leaves it intact and instantly restorable.
# Flat tarball: legacy move-aside (.bak) swap. apt/yum: dpkg/rpm wrote files.
if [ "$IS_VERSIONED" = "1" ]; then
  NEW_VER_DIR="$INSTALL_DIR/versions/$TARGET_VERSION"
  mkdir -p "$INSTALL_DIR/versions"

  if [ -n "$OLD_VER_TARGET" ] && [ "$NEW_VER_DIR" = "$OLD_VER_TARGET" ]; then
    # Re-upgrade to the already-active version: the running version dir IS the
    # target, so there is nothing to stage or repoint. Discard the freshly
    # downloaded copy (so we don't leave an extract/ residue inside the live
    # version dir) and fall through to the restart/health-check as a no-op
    # re-validation. `current` already points here.
    echo "[upgrade] Target version $TARGET_VERSION is already active; skipping stage + repoint (no-op)."
    emit_event B already-active "Target $TARGET_VERSION already active; no swap needed"
    rm -rf "$EXTRACT" 2>/dev/null || true
  else
    # The target differs from the active version (guaranteed by the branch above),
    # so removing any stale same-version dir can never touch the running version.
    if [ -d "$NEW_VER_DIR" ]; then rm -rf "$NEW_VER_DIR"; fi

    if ! mv "$EXTRACT" "$NEW_VER_DIR"; then
      echo "::error:: Failed to stage new version into $NEW_VER_DIR. Running version untouched; no damage."
      write_status "FAILED" "Failed to stage new version (versioned); running version intact at $OLD_VER_TARGET"
      exit 10
    fi

    chmod +x "$NEW_VER_DIR/Squid.Tentacle"
    [ -f "$NEW_VER_DIR/squid-calamari" ] && chmod +x "$NEW_VER_DIR/squid-calamari"

    # Only the legacy root scope can leave root-owned files here; the extract is already ours otherwise.
    if [ "$PHASE_B_AS_ROOT" = "1" ] && id "$SERVICE_USER" >/dev/null 2>&1; then
      chown -R "$SERVICE_USER:$SERVICE_USER" "$NEW_VER_DIR" 2>/dev/null || true
    fi

    # Activate atomically: ln into a temp name then rename onto `current`.
    ln -sfn "$NEW_VER_DIR" "$INSTALL_DIR/current.tmp"
    if ! mv -T "$INSTALL_DIR/current.tmp" "$INSTALL_DIR/current"; then
      rm -rf "$INSTALL_DIR/current.tmp" 2>/dev/null || true
      echo "::error:: Failed to repoint current -> $NEW_VER_DIR. Running version untouched; no damage."
      write_status "FAILED" "Failed to activate new version (current repoint); running version intact at $OLD_VER_TARGET"
      exit 10
    fi
  fi
elif [ "$INSTALL_METHOD" = "tarball" ] && [ "$PHASE_B_AS_ROOT" != "1" ]; then
  # Least-privilege host: only the part that needs the root-owned parent (/opt) goes through the helper, and
  # root never installs bytes the service user controls into a root-owned dir.
  #   service-owned install dir (install-tentacle.sh layout): flat-begin moves it aside and leaves an empty
  #     service-owned dir that we fill from our own extract (nothing path-dependent: any TMPDIR works).
  #   root-owned install dir (apt/rpm-managed host falling back to a tarball): flat-install-release has ROOT
  #     download + verify + extract the release for this exact version itself.
  chmod +x "$EXTRACT/Squid.Tentacle"
  [ -f "$EXTRACT/squid-calamari" ] && chmod +x "$EXTRACT/squid-calamari"

  SWAP_RC=0
  if [ -O "$INSTALL_DIR" ]; then
    run_priv flat-begin "$INSTALL_DIR" || SWAP_RC=$?
    if [ "$SWAP_RC" = "0" ] && ! cp -a "$EXTRACT"/. "$INSTALL_DIR"/; then
      run_priv flat-restore "$INSTALL_DIR" || true
      SWAP_RC=11
    fi
  else
    run_priv flat-install-release "$INSTALL_DIR" "$TARGET_VERSION" || SWAP_RC=$?
  fi

  case "$SWAP_RC" in
    0) ;;
    2)
      echo "::error:: Root could not download the release tarball for $TARGET_VERSION (see the upgrade-priv message above). The current install is untouched."
      write_status "FAILED" "Download failed (root-owned install dir: the upgrade helper downloads the release itself; for a mirror put its base URL in /etc/squid-tentacle/download-base-url)"
      exit 2 ;;
    3)
      echo "::error:: The downloaded archive is not a valid Tentacle release. The current install is untouched."
      write_status "FAILED" "Missing binary after extraction"
      exit 3 ;;
    7)
      echo "::error:: SHA256 mismatch on the release tarball downloaded by the upgrade helper. The current install is untouched."
      write_status "FAILED" "SHA256 mismatch"
      exit 7 ;;
    9)
      echo "::error:: CRITICAL: install move failed AND emergency restore ALSO failed — agent binaryless"
      write_status "ROLLBACK_CRITICAL_FAILED" "Install move failed AND emergency restore failed — agent is binaryless"
      exit 9 ;;
    11)
      echo "::error:: Failed to move new install into place — previous install restored"
      write_status "FAILED" "Install move failed (emergency restore ok or nothing to restore)"
      exit 11 ;;
    *)
      echo "::error:: Failed to back up current install ($INSTALL_DIR → $BAK_DIR) (helper exit $SWAP_RC). State unchanged; no damage."
      write_status "FAILED" "Failed to back up current install (pre-swap)"
      exit 10 ;;
  esac

  if [ -O "$INSTALL_DIR" ]; then
    ln -sf "$INSTALL_DIR/Squid.Tentacle" "$INSTALL_DIR/squid-tentacle"
  fi
  run_priv link-bin "$INSTALL_DIR" 2>/dev/null || true
elif [ "$INSTALL_METHOD" = "tarball" ]; then
  if [ -d "$BAK_DIR" ]; then sudo rm -rf "$BAK_DIR"; fi

  INSTALL_DIR_BACKED_UP=0
  if [ -d "$INSTALL_DIR" ]; then
    if ! sudo mv "$INSTALL_DIR" "$BAK_DIR"; then
      echo "::error:: Failed to back up current install ($INSTALL_DIR → $BAK_DIR). State unchanged; no damage."
      write_status "FAILED" "Failed to back up current install (pre-swap)"
      exit 10
    fi
    INSTALL_DIR_BACKED_UP=1
  fi

  if ! sudo mv "$EXTRACT" "$INSTALL_DIR"; then
    echo "::error:: Failed to move new install into place — attempting emergency restore"
    RESTORE_OK=0
    if [ "$INSTALL_DIR_BACKED_UP" = "1" ] && [ -d "$BAK_DIR" ]; then
      if sudo mv "$BAK_DIR" "$INSTALL_DIR"; then
        RESTORE_OK=1
      else
        echo "::error:: CRITICAL: emergency restore ALSO failed — agent binaryless"
      fi
    fi
    if [ "$INSTALL_DIR_BACKED_UP" = "1" ] && [ "$RESTORE_OK" = "0" ]; then
      write_status "ROLLBACK_CRITICAL_FAILED" "Install move failed AND emergency restore failed — agent is binaryless"
      exit 9
    fi
    write_status "FAILED" "Install move failed (emergency restore ok or nothing to restore)"
    exit 11
  fi

  sudo chmod +x "$INSTALL_DIR/Squid.Tentacle"
  [ -f "$INSTALL_DIR/squid-calamari" ] && sudo chmod +x "$INSTALL_DIR/squid-calamari"
  sudo ln -sf "$INSTALL_DIR/Squid.Tentacle" "$INSTALL_DIR/squid-tentacle"
  sudo ln -sf "$INSTALL_DIR/squid-tentacle" /usr/local/bin/squid-tentacle 2>/dev/null || true

  if id "$SERVICE_USER" >/dev/null 2>&1; then
    sudo chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR" 2>/dev/null || true
  fi
else
  # apt/yum: dpkg/rpm transactionally replaced /opt/squid-tentacle/* during
  # the install step. No swap needed; the binary is on disk waiting for the
  # service restart below to load it.
  echo "[upgrade] No swap needed for INSTALL_METHOD=$INSTALL_METHOD (package manager owns file placement)"
fi

write_status "SWAPPED" "New binary in place via $INSTALL_METHOD; about to restart service"
emit_event B swapped "Binary in place via $INSTALL_METHOD; restarting service"

# ── Graceful-stop drop-in (existing-fleet migration) ──────────────────────────
# KillMode=mixed: `systemctl stop` signals only the agent, so its drain protects running
# scripts (control-group, the default, SIGINTs every script at once). Wants/After
# network-online.target: the agent dials out at boot.
ensure_graceful_stop_dropin() {
  local dropin_dir="/etc/systemd/system/${SERVICE_NAME}.service.d"
  local dropin_file="$dropin_dir/squid-graceful-stop.conf"
  local desired
  desired=$(printf '[Unit]\nWants=network-online.target\nAfter=network-online.target\n\n[Service]\nKillMode=mixed\n')

  if [ "$(cat "$dropin_file" 2>/dev/null || true)" = "$desired" ]; then
    echo "[upgrade] Graceful-stop drop-in already present: $dropin_file"
    return 0
  fi

  # Least-privilege host: the helper writes the fixed drop-in for a validated unit name.
  if [ "$PHASE_B_AS_ROOT" != "1" ]; then
    if run_priv graceful-dropin "$SERVICE_NAME" 2>/dev/null; then
      echo "[upgrade] Installed graceful-stop drop-in: $dropin_file"
      emit_event B dropin-installed "Installed KillMode=mixed drop-in $dropin_file"
    else
      echo "::warning:: Could not install graceful-stop drop-in $dropin_file (continuing; upgrade unaffected)."
      emit_event B dropin-skipped "Graceful-stop drop-in not installed"
    fi
    return 0
  fi

  if sudo mkdir -p "$dropin_dir" 2>/dev/null \
     && printf '%s\n' "$desired" | sudo tee "$dropin_file" >/dev/null 2>&1 \
     && sudo systemctl daemon-reload 2>/dev/null; then
    echo "[upgrade] Installed graceful-stop drop-in: $dropin_file"
    emit_event B dropin-installed "Installed KillMode=mixed drop-in $dropin_file"
  else
    echo "::warning:: Could not install graceful-stop drop-in $dropin_file (continuing; upgrade unaffected)."
    emit_event B dropin-skipped "Graceful-stop drop-in not installed"
  fi
}

# ── Stop-budget helpers (drain-aware restart / rollback) ─────────────────────
# The agent drains running deployment scripts on stop (up to ShutdownDrainTimeoutSeconds, 300s) and
# the unit's TimeoutStopSec (330s) bounds that. Every systemctl wait below is sized from the unit's
# configured stop timeout instead of a fixed 30/90s, and a unit still `deactivating` is a WAIT, not
# a failure: moving directories under a live, draining agent is the one thing rollback must not do.
STOP_BUDGET_FLOOR_SECS=60
STOP_BUDGET_CEILING_SECS=900
STOP_BUDGET_MARGIN_SECS=30

# `systemctl show` prints timespans human-formatted ("5min 30s", "1h", "500ms", "infinity").
# Prints whole seconds (rounded up), "inf" for infinity, nothing when unparseable.
parse_systemd_timespan_secs() {
  case "$1" in
    infinity) echo inf; return 0 ;;
    "") return 0 ;;
  esac

  echo "$1" | awk '{
    total = 0
    for (i = 1; i <= NF; i++) {
      n = $i + 0; u = $i; sub(/^[0-9.]+/, "", u)
      if (u == "us") total += n / 1000000
      else if (u == "ms") total += n / 1000
      else if (u == "s" || u == "sec") total += n
      else if (u == "min") total += n * 60
      else if (u == "h") total += n * 3600
      else if (u == "d") total += n * 86400
      else if (u == "w") total += n * 604800
      else { print ""; exit }
    }
    printf "%d\n", total + 0.999
  }'
}

# Seconds to wait for the unit to stop: configured TimeoutStopSec + margin, clamped to [floor, ceiling].
compute_stop_budget_secs() {
  local raw secs budget
  raw=$(systemctl show -p TimeoutStopUSec "$SERVICE_NAME" 2>/dev/null | sed 's/^TimeoutStopUSec=//' || true)
  secs=$(parse_systemd_timespan_secs "$raw")

  if [ "$secs" = "inf" ]; then echo "$STOP_BUDGET_CEILING_SECS"; return 0; fi
  if ! [ "${secs:-0}" -gt 0 ] 2>/dev/null; then echo "$STOP_BUDGET_FLOOR_SECS"; return 0; fi

  budget=$((secs + STOP_BUDGET_MARGIN_SECS))
  if [ "$budget" -lt "$STOP_BUDGET_FLOOR_SECS" ]; then budget="$STOP_BUDGET_FLOOR_SECS"; fi
  if [ "$budget" -gt "$STOP_BUDGET_CEILING_SECS" ]; then budget="$STOP_BUDGET_CEILING_SECS"; fi

  echo "$budget"
}

unit_active_state() {
  systemctl show -p ActiveState "$SERVICE_NAME" 2>/dev/null | sed 's/^ActiveState=//' || true
}

# 0 once the unit is fully stopped (inactive/failed); 1 if it is still stopping/running after the budget.
wait_unit_stopped() {
  local i state
  for i in $(seq 1 "$STOP_BUDGET_SECS"); do
    state=$(unit_active_state)
    case "$state" in
      inactive|failed|"") return 0 ;;
    esac
    sleep 1
  done

  return 1
}

# Stop the unit and wait until systemd reports it stopped (a drain in progress is waited out).
stop_unit_and_wait() {
  timeout "$STOP_BUDGET_SECS" "${SVCCTL[@]}" stop "$SERVICE_NAME" 2>/dev/null || true
  wait_unit_stopped
}

# Rollback must not move directories under a live agent: bail out critically instead.
# $1 = what state the install is in on this path (it differs per install method), shown to the operator.
stop_unit_or_fail_rollback() {
  local install_state="${1:-install state unknown; inspect before retrying}"

  if stop_unit_and_wait; then return 0; fi

  echo "::error:: CRITICAL: $SERVICE_NAME still not stopped after ${STOP_BUDGET_SECS}s (state: $(unit_active_state)); refusing to touch install directories under a live agent."
  emit_event B rollback-fail "Unit still stopping after ${STOP_BUDGET_SECS}s; install directories left untouched"
  write_status "ROLLBACK_CRITICAL_FAILED" "Service still stopping after ${STOP_BUDGET_SECS}s; rollback not attempted: $install_state"
  exit 9
}

STOP_BUDGET_SECS=$(compute_stop_budget_secs)
# restart = stop (drain) + start; start keeps a 60s allowance on top.
RESTART_TIMEOUT_SECS=$((STOP_BUDGET_SECS + 60))
echo "[upgrade] Unit stop budget ${STOP_BUDGET_SECS}s, restart timeout ${RESTART_TIMEOUT_SECS}s"

# ── Service health predicates (one definition for the forward check AND every rollback) ──
# Healthy = unit active AND /healthz answers. `is-active` alone is not proof:
# the unit is Type=simple, so systemd reports `active` as soon as the process
# is forked — a binary that exits on startup reads as active on the first probe.
service_healthy() {
  systemctl is-active --quiet "$SERVICE_NAME" || return 1
  command -v curl >/dev/null 2>&1 || return 1
  curl -fsS --max-time 5 "$HEALTHCHECK_URL" >/dev/null 2>&1
}

# Observation window of the settle check. The production unit is Restart=on-failure with
# RestartSec=10: a binary that crashes u seconds after start is down (activating/auto-restart) for
# [u, u+10] and then back under a NEW PID with NRestarts+1. Sampling every second for 15s therefore
# catches any crash within the first 15s of uptime (the 10s restart gap plus 5s for startup crashes);
# the previous single 5s look only covered the first 5s of uptime, i.e. not even one restart cycle.
SETTLE_WINDOW_SECS=15

unit_main_pid() { systemctl show -p MainPID --value "$SERVICE_NAME" 2>/dev/null || true; }
unit_restart_count() { systemctl show -p NRestarts --value "$SERVICE_NAME" 2>/dev/null || true; }

# Proof that a restored version survives: the unit stays active across the settle window with the same
# main process and no restarts. Required for EVERY baseline (healthz alone is a single instant: a binary
# that answers /healthz and crashes seconds later would otherwise read as restored). `systemctl show`
# is readable without privileges.
service_stays_active() {
  local pid restarts i
  systemctl is-active --quiet "$SERVICE_NAME" || return 1
  pid=$(unit_main_pid)
  restarts=$(unit_restart_count)
  if [ -z "$pid" ] || [ "$pid" = "0" ]; then return 1; fi

  for i in $(seq 1 "$SETTLE_WINDOW_SECS"); do
    sleep 1
    systemctl is-active --quiet "$SERVICE_NAME" || return 1
    [ "$(unit_main_pid)" = "$pid" ] || return 1
    [ "$(unit_restart_count)" = "$restarts" ] || return 1
  done
}

# The version we rolled back to must survive the settle window (same PID, no restarts). When it also
# answered /healthz before the upgrade, it is additionally held to the forward check. When the baseline
# never answered (FAIL/unknown), demanding /healthz would escalate a faithful restore of the pre-upgrade
# state to ROLLBACK_CRITICAL_FAILED, so the settle alone vouches for it.
restored_service_healthy() {
  if [ "${BASELINE_HEALTHZ_PRE:-unknown}" = "OK" ]; then
    service_healthy || return 1
  fi

  service_stays_active
}

# Same HEALTHCHECK_RETRIES budget as the forward window: a restored binary that needs longer than a
# hard-coded 30s must not be reported ROLLBACK_CRITICAL_FAILED when the operator granted a longer window.
wait_for_restored_service() {
  local i
  for i in $(seq 1 "$HEALTHCHECK_RETRIES"); do
    if restored_service_healthy; then return 0; fi
    sleep 1
  done
  return 1
}

# Bring the unit back during rollback. A crash-on-start upgrade burns systemd's start limit
# (StartLimitBurst=3 / 120s) while the health window runs: until `reset-failed` clears the counter
# every start/restart is refused, even over a perfectly good restored binary. Neither step may abort
# the script (`set -e`): wait_for_restored_service is the only judge of whether the unit came back.
# $1 = systemctl verb (start | restart), $2 = timeout seconds.
rollback_start_unit() {
  "${SVCCTL[@]}" reset-failed "$SERVICE_NAME" 2>/dev/null || true
  timeout "$2" "${SVCCTL[@]}" "$1" "$SERVICE_NAME" 2>/dev/null || true
}

# Forward check: /healthz must answer within HEALTHCHECK_RETRIES AND the unit must then survive the settle
# window (same PID, no restarts). A new binary that answers /healthz and crashes seconds later would otherwise
# be recorded SUCCESS while systemd restarts it until the start limit. Worst case: HEALTHCHECK_RETRIES
# iterations of (is-active + curl --max-time 5 + 1s sleep) plus SETTLE_WINDOW_SECS.
wait_for_upgraded_service() {
  local i
  for i in $(seq 1 "$HEALTHCHECK_RETRIES"); do
    if service_healthy; then
      if service_stays_active; then
        emit_event B healthz-pass "Service active and healthz responded OK after $i second(s), stable for ${SETTLE_WINDOW_SECS}s"
        return 0
      fi

      emit_event B healthz-fail "Service answered healthz but did not stay active for ${SETTLE_WINDOW_SECS}s (crashed or restarted) - taking rollback path"
      return 1
    fi
    sleep 1
  done

  emit_event B healthz-fail "Service did not become healthy within ${HEALTHCHECK_RETRIES}s"
  return 1
}

# ── Restart service (safe: we are in our own scope cgroup) ────────────────────
echo "Restarting service $SERVICE_NAME ..."
emit_event B restart-start "Running systemctl restart $SERVICE_NAME"
HEALTH_OK=0
START_OK=1
timeout "$RESTART_TIMEOUT_SECS" "${SVCCTL[@]}" restart "$SERVICE_NAME" || {
  echo "::error:: systemctl restart exceeded ${RESTART_TIMEOUT_SECS}s or returned non-zero — taking rollback path."
  emit_event B restart-fail "systemctl restart failed or timed out (${RESTART_TIMEOUT_SECS}s)"
  START_OK=0
}

# ── Health check loop ────────────────────────────────────────────────────────
if [ "$START_OK" = "1" ]; then
  if wait_for_upgraded_service; then HEALTH_OK=1; fi
fi

# ── Post-restart version sanity ──────────────────────────────────────────────
# Use `version` subcommand (not --version — that falls through to RunCommand
# per CommandResolver and would hang bash forever waiting on the agent to
# exit, which it never does). timeout 5s caps old-binary fallback: if the
# currently-installed binary predates VersionCommand, `version` is an unknown
# verb, CLI exits non-zero, and we skip the comparison (treat as healthy).
if [ "$HEALTH_OK" = "1" ]; then
  RUNNING_VERSION=""
  if [ -x "$INSTALL_DIR/squid-tentacle" ]; then
    RUNNING_VERSION=$(timeout 5 "$INSTALL_DIR/squid-tentacle" version 2>/dev/null | head -1 || true)
  fi
  if [ -n "$RUNNING_VERSION" ] && [ "$RUNNING_VERSION" != "$TARGET_VERSION" ]; then
    echo "::warning:: Service is healthy but binary reports version '$RUNNING_VERSION' (expected '$TARGET_VERSION')."
    echo "Treating as failure to avoid silent partial upgrades — rolling back."
    HEALTH_OK=0
  fi
fi

if [ "$HEALTH_OK" = "1" ]; then
  echo "✓ Upgrade to $TARGET_VERSION successful via $INSTALL_METHOD"
  # Existing hosts keep the unit file generated at install time (KillMode=control-group,
  # After=network.target) until reinstall. Apply the graceful-stop settings via an idempotent
  # drop-in. Deliberately AFTER the restart succeeded: the stop that just happened ran under the
  # old settings exactly as before, so this upgrade's behaviour is unchanged; the drop-in takes
  # effect for the next stop. And BEFORE the terminal `success` event: the server reads the last
  # event as the outcome, so nothing may be emitted after it. Best-effort: a failure here must
  # never fail an upgrade.
  ensure_graceful_stop_dropin

  emit_event B success "Upgrade to $TARGET_VERSION successful via $INSTALL_METHOD"
  write_status "SUCCESS" "Agent restarted, healthz OK, --version matches target (method=$INSTALL_METHOD)"

  if [ "$INSTALL_METHOD" = "tarball" ]; then
    if [ "$PHASE_B_AS_ROOT" = "1" ]; then sudo rm -rf "$BAK_DIR"; else run_priv flat-discard "$INSTALL_DIR" 2>/dev/null || true; fi
  fi

  # Version GC (versioned only, best-effort): keep the newest N version dirs and
  # prune older ones so versions/ doesn't grow unbounded. Runs only AFTER success
  # is recorded, and NEVER deletes the active version (current's target). Retention
  # is tunable via SQUID_UPGRADE_KEEP_VERSIONS (default 3 = active + a couple of
  # rollback targets); a floor of 2 is enforced so a bad value can't strand rollback.
  if [ "$IS_VERSIONED" = "1" ]; then
    KEEP="${SQUID_UPGRADE_KEEP_VERSIONS:-3}"
    if ! [ "$KEEP" -ge 2 ] 2>/dev/null; then KEEP=2; fi

    CURRENT_REAL=$(readlink -f "$INSTALL_DIR/current" 2>/dev/null || true)
    KEPT=0
    for d in $(ls -1dt "$INSTALL_DIR"/versions/*/ 2>/dev/null); do
      d="${d%/}"
      KEPT=$((KEPT + 1))
      if [ "$KEPT" -le "$KEEP" ]; then continue; fi
      if [ "$(readlink -f "$d" 2>/dev/null)" = "$CURRENT_REAL" ]; then continue; fi
      rm -rf "$d" 2>/dev/null || true
    done
    emit_event B gc "Version GC: kept newest $KEEP version(s), pruned older"
  fi

  exit 0
fi

# ── Rollback ─────────────────────────────────────────────────────────────────
echo "::error:: Upgrade failed: $SERVICE_NAME did not become healthy after restart"

# C5 (1.5.x): consult the pre-upgrade baseline before assuming the upgrade
# itself is at fault. If healthz was already failing BEFORE we touched
# anything, the post-upgrade failure is most likely environmental (network
# blip, dependency unavailable, broken config) — not a regression in the
# new binary. Tagging this in the operator-facing detail prevents the team
# from chasing a phantom upgrade regression when the agent was actually
# unhealthy beforehand.
BASELINE_HEALTHZ_PRE="${SQUID_UPGRADE_BASELINE_HEALTHZ:-unknown}"
# Phase A's BASELINE_VERSION (line ~349) is propagated through the scope
# handoff via --setenv=SQUID_UPGRADE_BASELINE_VERSION=... — but the
# scoped bash starts as a fresh process with `set -u` enabled, so a bare
# `$BASELINE_VERSION` reference (used below in the rollback success
# message + ROLLED_BACK status detail) is "unbound variable" → bash
# exits 1, BEFORE write_status "ROLLED_BACK" runs, BEFORE `exit 4`.
# Operator-visible failure mode: last-upgrade.json stays at
# "ROLLING_BACK" forever even though the binary was actually restored.
# Caught by J.L.E.9 (E1uRollback_PhaseBHealthcheckFails_RestoresV1FromBak).
BASELINE_VERSION="${SQUID_UPGRADE_BASELINE_VERSION:-unknown}"
if [ "$BASELINE_HEALTHZ_PRE" = "FAIL" ]; then
  emit_event B baseline-was-fail "Pre-upgrade healthz was already FAIL — failure may be environmental, not upgrade-caused"
fi

if [ "$IS_VERSIONED" = "1" ]; then
  # Blue-green rollback: repoint `current` back to the previous version. The old
  # version directory was never touched during the swap, so this is instant and
  # cannot lose the previous binaries — even if the repoint or the restart fails,
  # the previous version remains intact on disk at $OLD_VER_TARGET.
  echo "Rolling back: repointing current -> $OLD_VER_TARGET ..."
  emit_event B rollback-start "Versioned rollback: repointing current to previous version"
  write_status "ROLLING_BACK" "Health check failed after restart — repointing current to previous version"

  stop_unit_or_fail_rollback "install directories not modified, previous version intact"

  ln -sfn "$OLD_VER_TARGET" "$INSTALL_DIR/current.tmp"
  if ! mv -T "$INSTALL_DIR/current.tmp" "$INSTALL_DIR/current"; then
    rm -rf "$INSTALL_DIR/current.tmp" 2>/dev/null || true
    echo "::error:: CRITICAL: failed to repoint current back to previous version."
    emit_event B rollback-fail "Failed to repoint current back; previous version dir still intact at $OLD_VER_TARGET"
    write_status "ROLLBACK_CRITICAL_FAILED" "Failed to repoint current; previous version intact at $OLD_VER_TARGET, manual repoint required"
    exit 9
  fi

  rollback_start_unit start 30

  ROLLBACK_OK=0
  if wait_for_restored_service; then ROLLBACK_OK=1; fi

  if [ "$ROLLBACK_OK" = "1" ]; then
    echo "Rollback succeeded; agent is healthy on the previous version."
    emit_event B rollback-ok "Versioned rollback succeeded; running previous version $BASELINE_VERSION"
    write_status "ROLLED_BACK" "New version failed health check; repointed current to previous version (was: $BASELINE_VERSION, healthz=$BASELINE_HEALTHZ_PRE)"
    exit 4
  fi

  echo "::error:: CRITICAL: rollback repoint succeeded but service won't start on the previous version."
  emit_event B rollback-fail "Repointed to previous version but service won't start; previous binaries intact at $OLD_VER_TARGET"
  write_status "ROLLBACK_CRITICAL_FAILED" "Repointed to previous version but service won't start; previous binaries intact at $OLD_VER_TARGET"
  exit 9
fi

if [ "$INSTALL_METHOD" = "tarball" ]; then
  echo "Rolling back via .bak directory (tarball method) ..."
  emit_event B rollback-start "Tarball method: restoring previous version from .bak directory"
  write_status "ROLLING_BACK" "Health check failed after restart — restoring previous version from $BAK_DIR"

  stop_unit_or_fail_rollback "install directory not modified; the new version is still installed and the previous version is preserved in $BAK_DIR"
  if [ "$PHASE_B_AS_ROOT" = "1" ]; then
    sudo rm -rf "$INSTALL_DIR"
    sudo mv "$BAK_DIR" "$INSTALL_DIR"
  else
    run_priv flat-restore "$INSTALL_DIR"
  fi
  rollback_start_unit start 30

  ROLLBACK_OK=0
  if wait_for_restored_service; then ROLLBACK_OK=1; fi

  if [ "$ROLLBACK_OK" = "1" ]; then
    echo "Rollback to previous version succeeded; agent is healthy on the old binary."
    emit_event B rollback-ok "Tarball rollback succeeded; running previous version $BASELINE_VERSION"
    # C5 (1.5.x): annotate the rollback detail with the pre-upgrade
    # baseline so operators see "we restored you to X-which-was-healthy"
    # vs the previous flat "previous version restored". Removes operator
    # ambiguity about what "previous version" was.
    write_status "ROLLED_BACK" "New binary failed health check; restored previous version (was: $BASELINE_VERSION, healthz=$BASELINE_HEALTHZ_PRE)"
    exit 4
  fi

  echo "::error:: CRITICAL: rollback also failed. Agent is in an unknown state."
  emit_event B rollback-fail "CRITICAL: tarball rollback also failed; agent in unknown state"
  write_status "ROLLBACK_CRITICAL_FAILED" "Agent in unknown state; manual intervention required"
  exit 9
fi

# Apply / discard the pre-upgrade apt snapshot. With the helper the snapshot is root-owned, taken from the
# signed repo and checksummed, and the helper re-verifies package name, version and sha256 before dpkg.
# Legacy host with no helper (refresh failed): the old sudo dpkg rule on the service-written snapshot.
rollback_apt_snapshot() {
  if [ "$PRIV_MODE" != "none" ]; then run_priv rollback-apt "$OLD_VERSION_APT"; return; fi
  sudo dpkg -i --force-downgrade "$SQUID_UPGRADE_ROLLBACK_SNAPSHOT"
}

discard_apt_snapshot() {
  if [ "$PRIV_MODE" != "none" ]; then run_priv snapshot-discard 2>/dev/null || true; return 0; fi
  sudo rm -f "$SQUID_UPGRADE_ROLLBACK_SNAPSHOT" 2>/dev/null || true
}

# ── apt auto-rollback (C1+C2, 1.6.0) ────────────────────────────────────────
# If Phase A's apt method downloaded a pre-upgrade snapshot .deb to
# /var/lib/squid-tentacle/rollback/ AND the post-restart healthz failed,
# auto-roll-back via `dpkg -i --force-downgrade snapshot.deb` + restart.
# Verify health after rollback; on failure, escalate to ROLLBACK_CRITICAL_FAILED.
#
# Snapshot path was propagated via SQUID_UPGRADE_ROLLBACK_SNAPSHOT env var
# from Phase A. Empty / file missing = snapshot unavailable (download failed,
# OLD_VERSION_APT was <none>, etc) → fall through to manual instructions.
if [ "$INSTALL_METHOD" = "apt" ] && [ -n "${SQUID_UPGRADE_ROLLBACK_SNAPSHOT:-}" ] && [ -f "$SQUID_UPGRADE_ROLLBACK_SNAPSHOT" ]; then
  echo "Auto-rollback: dpkg -i --force-downgrade $SQUID_UPGRADE_ROLLBACK_SNAPSHOT"
  emit_event B rollback-start "Auto-rollback via snapshot .deb at $SQUID_UPGRADE_ROLLBACK_SNAPSHOT"
  write_status "ROLLING_BACK" "Health check failed; restoring previous version via dpkg -i snapshot"

  stop_unit_or_fail_rollback "the new package is still installed; the pre-upgrade snapshot .deb was not applied, manual downgrade required"

  ROLLBACK_INSTALL_OK=0
  if rollback_apt_snapshot >/dev/null 2>&1; then
    ROLLBACK_INSTALL_OK=1
  fi

  if [ "$ROLLBACK_INSTALL_OK" = "1" ]; then
    rollback_start_unit restart "$RESTART_TIMEOUT_SECS"

    ROLLBACK_OK=0
    if wait_for_restored_service; then ROLLBACK_OK=1; fi

    if [ "$ROLLBACK_OK" = "1" ]; then
      emit_event B rollback-ok "Auto-rolled back to ${BASELINE_VERSION:-previous version} via apt snapshot"
      # Cleanup snapshot now that we've used it (it's stale).
      discard_apt_snapshot
      write_status "ROLLED_BACK" "Auto-rolled back from $TARGET_VERSION to ${BASELINE_VERSION:-previous version} via apt snapshot dpkg -i (was: healthz=$BASELINE_HEALTHZ_PRE)"
      exit 4
    fi

    echo "::error:: Auto-rollback dpkg -i succeeded but service failed to start. Agent in unknown state."
    emit_event B rollback-fail "Auto-rollback dpkg -i succeeded but service failed to start"
    write_status "ROLLBACK_CRITICAL_FAILED" "Snapshot dpkg -i succeeded but service failed; manual intervention required"
    exit 9
  fi

  echo "::warning:: Auto-rollback dpkg -i failed; falling through to manual instruction"
  emit_event B rollback-fail "Auto-rollback dpkg -i itself failed; printing manual instruction"
  # Fall through to the manual-instruction block below.
fi

# Native downgrade through the helper (validated version, fixed argv) on least-privilege hosts; the legacy
# sudo rule otherwise.
rollback_yum_downgrade() {
  if [ "$PRIV_MODE" != "none" ]; then run_priv rollback-pkg "$YUM_BIN_FOR_ROLLBACK" "$OLD_VERSION_RPM"; return; fi
  sudo "$YUM_BIN_FOR_ROLLBACK" downgrade -y "squid-tentacle-${OLD_VERSION_RPM}"
}

# ── yum auto-rollback (C3, 1.6.0) ──────────────────────────────────────────
# Simpler than apt because dnf natively supports `dnf downgrade` and our
# RPM repo (createrepo_c) keeps the last 5 versions indexed. No snapshot
# needed — just invoke dnf downgrade and verify health.
#
# OLD_VERSION_RPM was captured by YumUpgradeMethod's Phase A snippet.
# Empty / "<none>" = first-time install or capture failed → skip auto-
# rollback, fall through to manual instruction.
if [ "$INSTALL_METHOD" = "yum" ] && [ -n "${OLD_VERSION_RPM:-}" ] && [ "$OLD_VERSION_RPM" != "<none>" ]; then
  YUM_BIN_FOR_ROLLBACK=""
  if   command -v dnf >/dev/null 2>&1; then YUM_BIN_FOR_ROLLBACK=dnf
  elif command -v yum >/dev/null 2>&1; then YUM_BIN_FOR_ROLLBACK=yum
  fi

  if [ -n "$YUM_BIN_FOR_ROLLBACK" ]; then
    echo "Auto-rollback: $YUM_BIN_FOR_ROLLBACK downgrade -y squid-tentacle-${OLD_VERSION_RPM}"
    emit_event B rollback-start "Auto-rollback via $YUM_BIN_FOR_ROLLBACK downgrade to ${OLD_VERSION_RPM}"
    write_status "ROLLING_BACK" "Health check failed; restoring previous version via $YUM_BIN_FOR_ROLLBACK downgrade"

    stop_unit_or_fail_rollback "the new package is still installed; the downgrade was not applied, manual downgrade required"

    if rollback_yum_downgrade >/dev/null 2>&1; then
      rollback_start_unit restart "$RESTART_TIMEOUT_SECS"

      ROLLBACK_OK=0
      if wait_for_restored_service; then ROLLBACK_OK=1; fi

      if [ "$ROLLBACK_OK" = "1" ]; then
        emit_event B rollback-ok "Auto-rolled back to ${BASELINE_VERSION:-${OLD_VERSION_RPM}} via $YUM_BIN_FOR_ROLLBACK downgrade"
        write_status "ROLLED_BACK" "Auto-rolled back from $TARGET_VERSION to ${OLD_VERSION_RPM} via $YUM_BIN_FOR_ROLLBACK downgrade (was: healthz=$BASELINE_HEALTHZ_PRE)"
        exit 4
      fi

      echo "::error:: Auto-rollback $YUM_BIN_FOR_ROLLBACK downgrade succeeded but service failed to start. Agent in unknown state."
      emit_event B rollback-fail "Rollback $YUM_BIN_FOR_ROLLBACK downgrade succeeded but service failed to start"
      write_status "ROLLBACK_CRITICAL_FAILED" "Rollback dnf downgrade succeeded but service failed; manual intervention required"
      exit 9
    fi

    echo "::warning:: Auto-rollback $YUM_BIN_FOR_ROLLBACK downgrade failed; falling through to manual instruction"
    emit_event B rollback-fail "Auto-rollback $YUM_BIN_FOR_ROLLBACK downgrade itself failed; printing manual instruction"
    # Fall through to the manual-instruction block below.
  fi
fi

# ── apt/yum: manual rollback fallback ──────────────────────────────────────
# When auto-rollback isn't possible (snapshot missing, dpkg -i failed, or
# yum method without snapshot), print a copy-paste-ready downgrade command
# in the status detail so operators have a single-line recovery path.
#
#   apt: reprepro's APT repo only keeps the LATEST version (one-version-per-
#     package-per-arch model). Old versions aren't in `stable` anymore, so
#     `apt-get install --allow-downgrades squid-tentacle=OLD` fails.
#     Workaround: download the retained-forever .deb from GitHub Releases
#     + `dpkg -i`, then systemctl restart.
#
#   yum: createrepo_c's repomd indexes every .rpm we leave in the pool; our
#     publish workflow keeps the last 5 per arch. `dnf downgrade` resolves
#     cleanly as long as OLD_VERSION is within that window.
#
# Version sanitization (audit J1): dpkg-query / rpm -q should return plain
# semver-ish strings, but a corrupted package DB could surface bytes with
# shell metacharacters. If an operator copy-pastes a DOWNGRADE_CMD string
# with unescaped shell metachars, their interactive shell could execute
# unintended commands. Safe_version() pins the value to a conservative
# character class; anything outside it collapses to the placeholder so
# the displayed command stays benign and obviously-incomplete.
safe_version() {
  local raw="${1:-}"
  # Allow: semver chars only — alnum, dot, underscore, hyphen, tilde, plus.
  # Anything else ($, `, space, ;, &, |, <, >, \, quotes, newline, …) rejects.
  if printf '%s' "$raw" | grep -qE '^[a-zA-Z0-9._~+-]+$'; then
    printf '%s' "$raw"
  else
    printf '<previous-version>'
  fi
}

OLD_VERSION_APT_SAFE=$(safe_version "$OLD_VERSION_APT")
OLD_VERSION_RPM_SAFE=$(safe_version "$OLD_VERSION_RPM")

case "$INSTALL_METHOD" in
  apt)
    ARCH_DEB=$(dpkg --print-architecture 2>/dev/null || echo amd64)
    DOWNGRADE_CMD="curl -fsSLo /tmp/squid-tentacle-rollback.deb \"https://github.com/SolarifyDev/Squid/releases/download/${OLD_VERSION_APT_SAFE}/squid-tentacle_${OLD_VERSION_APT_SAFE}_${ARCH_DEB}.deb\" && sudo dpkg -i /tmp/squid-tentacle-rollback.deb && sudo systemctl restart $SERVICE_NAME"
    ;;
  yum)
    DOWNGRADE_CMD="sudo dnf downgrade -y squid-tentacle-${OLD_VERSION_RPM_SAFE} && sudo systemctl restart $SERVICE_NAME"
    ;;
  *)
    DOWNGRADE_CMD="(unknown method '$INSTALL_METHOD' — manual intervention required)"
    ;;
esac

echo "::error:: $INSTALL_METHOD method — automatic rollback not implemented. To recover:"
echo "  $DOWNGRADE_CMD"
write_status "ROLLBACK_NEEDED" "$INSTALL_METHOD upgrade failed health check; manual rollback required: $DOWNGRADE_CMD"
exit 4
