using System.Diagnostics;
using System.IO;
using Squid.Core.Services.Machines.Upgrade;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// Script-as-data tests. The bash upgrade script has 17 steps, 9 exit codes,
/// atomic swap, rollback, rollback-verification — the most complex piece of
/// the feature AND historically had zero automated coverage. Until the Phase 2
/// fake-systemd integration suite lands, this class holds the line via:
///
/// <list type="number">
///   <item><b>Syntax guardrail</b> — <c>bash -n</c> subprocess rejects any
///         edit that breaks parsing (missing <c>fi</c> / unmatched quotes).</item>
///   <item><b>Invariant grep</b> — every exit code + every critical flow
///         anchor has a pinned string assertion; removing or renaming one
///         fails here before any agent would observe it.</item>
/// </list>
///
/// These are deliberately coarse — they don't simulate runtime. A refactor
/// that rewires logic without changing the anchor strings won't be caught;
/// that's Phase 2's job. But accidental deletion of a safety net (e.g.
/// someone drops the rollback verification loop) is caught immediately.
/// </summary>
public sealed class UpgradeLinuxTentacleScriptTests
{
    private static readonly string RenderedScript = LinuxTentacleUpgradeStrategy.BuildScript("1.4.2");

    // ── Syntax guardrail ────────────────────────────────────────────────────

    [Fact]
    public void BashSyntaxCheck_RenderedScriptParsesCleanly()
    {
        // bash -n: parse without executing. Fails on missing fi/done, unbalanced
        // quotes, heredoc typos — all the things that would otherwise ship
        // broken to a real agent. Skipped on boxes without bash (shouldn't
        // happen — we run on Linux CI + developer macOS, both have bash).
        var bashPath = ResolveBash();

        if (bashPath == null)
        {
            // Ship with a warning rather than silent skip — CI should always
            // have bash; if this triggers, investigate.
            Assert.Fail("bash not found on this host — cannot run syntax check. Install bash or mark this test Skip.");
            return;
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"squid-upgrade-script-syntest-{Guid.NewGuid():N}.sh");
        File.WriteAllText(tempPath, RenderedScript);

        try
        {
            var result = RunProcess(bashPath, $"-n \"{tempPath}\"");

            result.ExitCode.ShouldBe(0,
                $"bash -n reported syntax errors — the embedded script is broken and would fail at runtime on any agent.\nstderr:\n{result.Stderr}");
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    // ── Shebang + strict mode ───────────────────────────────────────────────

    [Fact]
    public void Script_StartsWithBashShebang()
    {
        RenderedScript.ShouldStartWith("#!/usr/bin/env bash",
            customMessage: "must use env-resolved bash so the script works whether bash lives at /bin/bash or /usr/local/bin/bash");
    }

    [Fact]
    public void Script_UsesStrictMode_SetEuoPipefail()
    {
        // Without `-e`: a step failure doesn't abort → partial install.
        // Without `-u`: a typo'd variable becomes empty string → rm -rf "" → harmless but surprising.
        // Without `-o pipefail`: pipeline failures masked → download-validate pipe silently succeeds.
        RenderedScript.ShouldContain("set -euo pipefail");
    }

    // ── Versioned (blue-green) upgrade ──────────────────────────────────────

    [Fact]
    public void Versioned_DetectsCurrentPointerAndCapturesRollbackAnchor()
    {
        RenderedScript.ShouldContain("if [ -L \"$INSTALL_DIR/current\" ]; then",
            customMessage: "must detect the versioned layout by testing whether $INSTALL_DIR/current is a symlink");
        RenderedScript.ShouldContain("IS_VERSIONED=1");
        RenderedScript.ShouldContain("OLD_VER_TARGET=$(readlink -f \"$INSTALL_DIR/current\"",
            customMessage: "must capture the previous version dir (the rollback anchor) before any change");
    }

    [Fact]
    public void Versioned_ForcesTarballMethod_SkippingAptYum()
    {
        // apt/yum write flat files and would orphan the `current` pointer, so a
        // versioned install must always upgrade via the inline tarball path.
        RenderedScript.ShouldContain("Versioned installs bypass the package-manager methods",
            customMessage: "versioned installs must skip apt/yum and force the tarball path");
    }

    [Fact]
    public void Versioned_SwapsAtomicallyWithoutTouchingRunningVersion()
    {
        RenderedScript.ShouldContain("NEW_VER_DIR=\"$INSTALL_DIR/versions/$TARGET_VERSION\"",
            customMessage: "the new version must be staged into versions/<target>, not over the running version");
        RenderedScript.ShouldContain("[ \"$NEW_VER_DIR\" = \"$OLD_VER_TARGET\" ]",
            customMessage: "a re-upgrade to the already-active version must be a no-op — the running version directory is never deleted/overwritten (it IS the active target)");
        RenderedScript.ShouldContain("mv -T \"$INSTALL_DIR/current.tmp\" \"$INSTALL_DIR/current\"",
            customMessage: "current must be repointed atomically via `mv -T` (rename), never rm+recreate");
    }

    [Fact]
    public void Versioned_GC_PrunesOldVersionsKeepingNewest()
    {
        RenderedScript.ShouldContain("SQUID_UPGRADE_KEEP_VERSIONS",
            customMessage: "version GC retention must be tunable via the SQUID_UPGRADE_KEEP_VERSIONS env var");
        RenderedScript.ShouldContain("KEEP=2",
            customMessage: "GC must floor retention at 2 (active + a rollback target) so a bad value can't strand rollback");
        RenderedScript.ShouldContain("ls -1dt",
            customMessage: "GC must enumerate version dirs newest-first (by mtime) to keep the newest N and prune older");
    }

    [Fact]
    public void Versioned_SameVersionReupgrade_IsNoOp()
    {
        RenderedScript.ShouldContain("already-active",
            customMessage: "a re-upgrade to the already-active version must emit an `already-active` event and skip stage+repoint (no extract/ residue in the live version dir)");
    }

    [Fact]
    public void Versioned_RollbackRepointsToPreviousVersion_AndKeepsItIntactOnFailure()
    {
        RenderedScript.ShouldContain("Versioned rollback: repointing current to previous version",
            customMessage: "the versioned rollback must repoint `current` back to the previous version");
        RenderedScript.ShouldContain("ln -sfn \"$OLD_VER_TARGET\" \"$INSTALL_DIR/current.tmp\"",
            customMessage: "rollback must point current back at the previous version dir ($OLD_VER_TARGET)");
        // The previous version dir is never touched during the swap, so even a failed
        // rollback leaves it intact — the critical-failure status must say so.
        RenderedScript.ShouldContain("previous version intact at $OLD_VER_TARGET",
            customMessage: "ROLLBACK_CRITICAL_FAILED status must state the previous version is still intact on disk");
    }

    [Fact]
    public void Versioned_PropagatesFlagsThroughScopeHandoff()
    {
        RenderedScript.ShouldContain("--setenv=IS_VERSIONED=\"$IS_VERSIONED\"",
            customMessage: "IS_VERSIONED must cross the systemd-run scope boundary into Phase B");
        RenderedScript.ShouldContain("--setenv=OLD_VER_TARGET=\"$OLD_VER_TARGET\"",
            customMessage: "OLD_VER_TARGET (the rollback anchor) must cross into Phase B");
    }

    // ── Exit code taxonomy — 9 codes, each anchor pinned ────────────────────

    [Theory]
    [InlineData("exit 1", "unsupported architecture")]
    [InlineData("exit 2", "download failure")]
    [InlineData("exit 3", "missing binary after extraction")]
    [InlineData("exit 4", "rollback succeeded after upgrade failure")]
    [InlineData("exit 5", "insufficient disk space")]
    [InlineData("exit 6", "target URL not reachable")]
    [InlineData("exit 7", "SHA256 mismatch")]
    [InlineData("exit 8", "libc/glibc compat check failed")]
    [InlineData("exit 9", "CRITICAL — rollback ALSO failed")]
    [InlineData("exit 10", "pre-swap backup creation failed (state unchanged)")]
    [InlineData("exit 11", "install-to-target failed, emergency rolled back")]
    public void Script_HasExitCodeForEveryDocumentedFailureMode(string exitStatement, string semanticMeaning)
    {
        // Each exit code is operator-visible — it drives the Failed detail
        // and the runbook. Accidental deletion of any of these would
        // collapse two failure modes into one opaque "exit N" message.
        RenderedScript.ShouldContain(exitStatement,
            customMessage: $"exit code for '{semanticMeaning}' missing — operator would lose the ability to distinguish this failure mode");
    }

    [Fact]
    public void Script_ExitZero_ReservedForSuccess()
    {
        // The final "upgrade successful" path. If this disappears, the
        // script never signals success and Halibut observer would treat
        // every run as Failed. Note: `$TARGET_VERSION` here is a BASH
        // variable (runtime), not a server-side placeholder — the version
        // is resolved inside the agent, not substituted at template-build.
        RenderedScript.ShouldContain("exit 0");
        RenderedScript.ShouldContain("Upgrade to $TARGET_VERSION successful",
            customMessage: "agent-side runtime version MUST appear in the success message so log lines show exactly which version was installed");
        RenderedScript.ShouldContain("TARGET_VERSION=\"1.4.2\"",
            customMessage: "server-side placeholder must substitute the operator-supplied version at the top of the script");
    }

    // ── Critical flow anchors (refactor-resistant invariants) ───────────────

    [Fact]
    public void Script_UsesFlockForIdempotency_NotTouchFileCheck()
    {
        // Audit N-8: flock is SIGKILL-safe, touch+trap is not. A regression
        // would drop the `flock -n` line and go back to TOCTOU + orphan files.
        RenderedScript.ShouldContain("flock -n",
            customMessage: "must use kernel flock for idempotency, not file-existence check");
        // Lock file lives in the squid-tentacle-owned state dir, NOT /tmp.
        // Production hit: a stale root-owned /tmp lock from a previous debug
        // session blocked the service user from starting new upgrades
        // ("touch: Permission denied") because /tmp's sticky bit prevents
        // non-owners from overwriting. The state dir's ownership invariant
        // (always squid-tentacle) eliminates that class of bug.
        RenderedScript.ShouldContain("STATUS_DIR=\"/var/lib/squid-tentacle\"",
            customMessage: "STATUS_DIR must resolve to the canonical path install-tentacle.sh pre-creates with squid-tentacle ownership");
        RenderedScript.ShouldNotContain("/tmp/squid-tentacle-upgrade-",
            customMessage: "/tmp lock path was abandoned — sticky-bit + Phase B root runs was a sharp edge we shouldn't regress to");
    }

    [Fact]
    public void Script_LockFile_SingleFileAcrossAllVersions_NotVersionedPerTarget()
    {
        // Concurrency regression guard. Pre-1.6.x the LOCK_FILE path embedded
        // $TARGET_VERSION:
        //
        //   LOCK_FILE="$STATUS_DIR/upgrade-$TARGET_VERSION.lock"
        //
        // This only serialized SAME-version redeliveries. If an operator
        // clicked "Upgrade to 1.6.0" at t=0 and reconsidered at t=5s and
        // clicked "Upgrade to 1.6.1", the two scripts acquired DIFFERENT
        // flock files and ran concurrently:
        //   - Both contended for the system-wide dpkg lock
        //     (/var/lib/dpkg/lock-frontend)
        //   - Both wrote to the single $STATUS_FILE
        //     (/var/lib/squid-tentacle/last-upgrade.json), last-writer-wins
        //   - Both emitted to the single $EVENTS_FILE
        //     (/var/lib/squid-tentacle/upgrade-events.jsonl), interleaved
        //   - dpkg-level contention, torn rollback state, opaque final outcome
        //
        // Fix: pin LOCK_FILE to a SINGLE per-host file —
        // $STATUS_DIR/upgrade.lock — so BOTH same-version redeliveries AND
        // different-version concurrent dispatches serialize on the same
        // flock. The second arrival correctly detects the held lock and
        // exits 0 as a no-op. Matches Octopus's machine-level serialization
        // semantics.
        //
        // This test pins both directions: positive (new literal present)
        // and negative (old pattern absent) so an incomplete refactor
        // can't partially regress.
        RenderedScript.ShouldContain("LOCK_FILE=\"$STATUS_DIR/upgrade.lock\"",
            customMessage:
                "LOCK_FILE must be a single per-host file with NO version suffix. " +
                "A versioned lock lets a second operator click on a different target " +
                "version bypass the first dispatch's flock and race into the same " +
                "dpkg / status-file / events-file writes. Matches Octopus's " +
                "per-machine upgrade lease semantics.");

        RenderedScript.ShouldNotContain("upgrade-$TARGET_VERSION.lock",
            customMessage:
                "Regression: per-version LOCK_FILE reintroduces the concurrent-different-" +
                "version race described above. If this assertion fails, someone brought " +
                "back the pre-1.6.x pattern — revert and keep a single upgrade.lock.");
    }

    [Fact]
    public void Script_FlockGuard_IsGatedOnPhaseA_NotRerunInScope()
    {
        // Bug #5 from 1.4.3 E2E testing: the flock guard was at the top of
        // the script BEFORE the `SQUID_UPGRADE_SCOPED` check. Phase A's
        // `exec sudo systemd-run --scope ... bash scoped.sh` replaces bash
        // with sudo — sudo inherits the lock fd and holds it open until it
        // exits, which happens AFTER the scope body returns. Phase B inside
        // the scope then re-runs the flock check, sees the lock held (by
        // parent sudo), and exits 0 as "already in progress — no-op". Net
        // effect: upgrade dies silently after Phase A, service never
        // restarts, status file stays at IN_PROGRESS forever.
        //
        // Fix: wrap the flock block inside `if [ -z "$SQUID_UPGRADE_SCOPED" ]`
        // so Phase B skips it (it's trivially the only instance — systemd-run
        // makes exactly one scope).
        //
        // Pin by locating the ACTIVE flock line (`if ! flock -n` — not the
        // comment mentions of "flock -n") and verifying a SQUID_UPGRADE_SCOPED
        // check appears above it in the source.
        var flockIdx = RenderedScript.IndexOf("if ! flock -n", StringComparison.Ordinal);
        flockIdx.ShouldBeGreaterThan(-1, "active `if ! flock -n` guard must still exist for Phase A idempotency");

        var preFlock = RenderedScript.Substring(0, flockIdx);

        // The Phase A gate must appear BEFORE the flock — not after.
        var gateIdx = preFlock.LastIndexOf("if [ -z \"${SQUID_UPGRADE_SCOPED:-}\" ]", StringComparison.Ordinal);
        gateIdx.ShouldBeGreaterThan(-1,
            "the flock guard MUST be wrapped in an `if [ -z \"${SQUID_UPGRADE_SCOPED:-}\" ]` block. " +
            "Without this gate, Phase B's re-run of the script (inside the systemd-run scope) " +
            "would re-acquire flock on the same file — but sudo (the parent exec chain) still " +
            "holds the lock fd until it exits, so Phase B sees 'already in progress' and exits 0. " +
            "The upgrade dies silently after Phase A with status IN_PROGRESS and no service restart.");
    }

    [Fact]
    public void Script_UsesPosixDf_NotGnuOutputAvail()
    {
        // Audit H-13: df --output=avail is GNU-only (breaks Alpine/BusyBox).
        // Regression guard: this invariant locks in POSIX-portable awk.
        RenderedScript.ShouldContain("df -P -k",
            customMessage: "must use POSIX df (busybox/alpine compatible)");
        RenderedScript.ShouldNotContain("--output=avail",
            customMessage: "--output is a GNU coreutils extension — not available on Alpine / BusyBox");
    }

    [Fact]
    public void Script_WrapsSystemctlInTimeout()
    {
        // Audit H-7: without timeout, a hung systemd unit eats the entire
        // Halibut script budget. Both restart (90s) and fallback stop (30s)
        // are wrapped. Rollback paths also wrap systemctl calls.
        RenderedScript.ShouldContain("timeout \"$RESTART_TIMEOUT_SECS\" \"${SVCCTL[@]}\" restart",
            customMessage: "main service restart (in scope) must be capped");
        RenderedScript.ShouldContain("rollback_start_unit start 30",
            customMessage: "rollback start must be capped");
    }

    // ── Phase 1 architecture: scope detach + out-of-band status file ────────

    [Fact]
    public void Script_DetachesToScope_BeforeTouchingService()
    {
        // The bug that motivated Phase 1: the script used to do
        // `sudo systemctl stop squid-tentacle` from INSIDE the tentacle's
        // cgroup — systemd's KillMode=control-group default would then SIGTERM
        // the bash script along with the service, leaving the swap half-done
        // and no continuing logs. `systemd-run --scope` migrates the remaining
        // steps (swap, restart, health check) into a separate cgroup so
        // systemctl stop only kills the service, not us. See
        // systemd-run(1) --scope docs: "Create a transient .scope unit".
        RenderedScript.ShouldContain("systemd-run --scope",
            customMessage: "scope detach is the ONLY reliable way to survive systemctl stop of the parent service; without it every upgrade self-kills");
        RenderedScript.ShouldContain("--collect",
            customMessage: "--collect makes the transient scope auto-remove on exit; without it leaked scopes accumulate in `systemctl list-units --scope`");
    }

    [Fact]
    public void Script_DoesNotStopOrStartSelf_FromPreScopePhase()
    {
        // Regression guard for the class of bug that caused the production
        // incident: ANY `systemctl stop|start|restart squid-tentacle` before
        // the scope-detach exec is a self-kill. The detach point MUST come
        // before any service-manipulation command.
        var scopeExecIdx = RenderedScript.IndexOf("\n  sudo systemd-run --scope --collect", StringComparison.Ordinal);
        scopeExecIdx.ShouldBeGreaterThan(-1, "scope exec boundary must be present");

        var preScope = RenderedScript.Substring(0, scopeExecIdx);

        preScope.ShouldNotContain("systemctl stop \"$SERVICE_NAME\"",
            customMessage: "pre-scope section must not stop the tentacle — that would self-kill");
        preScope.ShouldNotContain("systemctl restart \"$SERVICE_NAME\"",
            customMessage: "pre-scope section must not restart the tentacle — same self-kill class");
        preScope.ShouldNotContain("systemctl start \"$SERVICE_NAME\"",
            customMessage: "pre-scope section has no reason to start the service; start only happens in scope after swap");
    }

    [Fact]
    public void Script_StatusFileAtKnownPath_ForOutOfBandReporting()
    {
        // Halibut connection dies when tentacle restarts mid-upgrade (expected).
        // Out-of-band status reporting via /var/lib/squid-tentacle/last-upgrade.json
        // lets the server read the final outcome on next health check, matching
        // Octopus's "ExitCode-on-disk + server polls" pattern.
        RenderedScript.ShouldContain("/var/lib/squid-tentacle/last-upgrade.json",
            customMessage: "status file at canonical path is how the server learns the final outcome after the Halibut disconnect");
    }

    [Theory]
    [InlineData("write_status \"IN_PROGRESS\"", "written BEFORE scope detach so a crash mid-dispatch is visible")]
    [InlineData("write_status \"SWAPPED\"", "written after the binary is swapped in — point of no return")]
    [InlineData("write_status \"SUCCESS\"", "terminal success — health check passed + version matches")]
    [InlineData("write_status \"ROLLED_BACK\"", "terminal failure with clean rollback to previous version")]
    [InlineData("write_status \"ROLLBACK_CRITICAL_FAILED\"", "terminal failure where rollback ALSO failed — agent is in unknown state")]
    public void Script_WritesStatusPhase(string statusLiteral, string semanticMeaning)
    {
        RenderedScript.ShouldContain(statusLiteral,
            customMessage: $"missing status phase '{statusLiteral}' — {semanticMeaning}. The server consumes these to drive FE upgrade state.");
    }

    [Fact]
    public void Script_EmergencyRestoreFailure_EscalatesToExit9_NotExit11()
    {
        // Round-4 audit B1: Round-3 A1 introduced emergency-restore for the
        // mv-window bug. But if the emergency restore ITSELF fails, the
        // script previously still returned exit 11 ("rolled back, healthy"),
        // which is a LIE — state is actually "agent binaryless, manual
        // intervention required" (semantically identical to exit 9).
        //
        // Fix: if we tried to restore AND failed, escalate to exit 9. Only
        // exit 11 when restore succeeded OR when there was nothing to
        // restore (fresh first-time install had no backup).
        //
        // Two anchor strings on adjacent lines pin the branch shape:
        RenderedScript.ShouldContain("emergency restore ALSO failed");
        RenderedScript.ShouldContain("RESTORE_OK",
            customMessage: "must track whether emergency restore succeeded to decide exit 9 vs exit 11");
    }

    [Fact]
    public void Script_HasExplicitFailureBranchesForEachMvInAtomicSwap()
    {
        // Audit Round-3 discovery: between `mv INSTALL_DIR → .bak` and
        // `mv new → INSTALL_DIR` there's a window where INSTALL_DIR doesn't
        // exist. If the second mv fails (disk full, SELinux, inode exhaust,
        // cross-filesystem), `set -e` aborts BEFORE the rollback block
        // runs — agent is left binaryless and the operator has to SSH in.
        //
        // This test pins the presence of explicit failure handling at each
        // mv: a regression that reverts to naive "just let set -e abort"
        // re-opens the binary-less window.
        RenderedScript.ShouldContain("Failed to back up current install",
            customMessage: "first mv failure must have an explicit error message + exit 10, not just set -e abort");
        RenderedScript.ShouldContain("Failed to move new install into place",
            customMessage: "second mv failure must have an explicit error message + emergency rollback + exit 11");
        RenderedScript.ShouldContain("emergency restore",
            customMessage: "the second-mv-failed branch MUST contain emergency restoration — otherwise agent is left binaryless");
    }

    [Fact]
    public void Script_HasRollbackPath_AndVerifiesRollbackHealth()
    {
        // Rollback is THE most important safety net. Regression scenario:
        // someone simplifies the rollback block and removes the post-rollback
        // health loop → rollback appears successful even when it isn't →
        // agent is in unknown state but server thinks it recovered.
        // Phase 2 Part 2: rollback strategy now branches by INSTALL_METHOD —
        // tarball gets the full .bak restore + health verify (asserted here),
        // apt/yum print a manual downgrade command (covered by separate test).
        RenderedScript.ShouldContain("Rolling back via .bak directory",
            customMessage: "tarball-method rollback must remain the default safety net");
        RenderedScript.ShouldContain("Rollback to previous version succeeded",
            customMessage: "rollback MUST be verified before claiming success");
        RenderedScript.ShouldContain("CRITICAL",
            customMessage: "rollback-failed must surface as CRITICAL so operator knows manual intervention needed");
    }

    [Fact]
    public void Script_OpportunisticSha256Fetch_ActivatesWhenPlaceholderIsEmpty()
    {
        // Audit A6: Phase 1 ships with EXPECTED_SHA256 = empty (release pipeline
        // hasn't started publishing .sha256 files yet). Once it does, this
        // bash-side opportunistic fetch picks them up automatically without
        // needing a server-side change. The `.sha256` URL convention follows
        // the tarball URL exactly, + the extension.
        RenderedScript.ShouldContain("${DOWNLOAD_URL}.sha256",
            customMessage: "script must attempt to fetch the SHA companion file when no pre-set hash is supplied");
        RenderedScript.ShouldContain("Fetched expected SHA256",
            customMessage: "must log when the SHA was auto-discovered so ops can correlate with release pipeline uptime");
    }

    [Fact]
    public void Script_FetchedShaIs64HexValidated_GarbageResponsesIgnored()
    {
        // If Docker Hub / GitHub returns an HTML 404 page, or the .sha256 file
        // is truncated/corrupted, we must NOT use it — otherwise a random
        // string gets compared to the computed SHA and the upgrade fails
        // with exit 7 (SHA mismatch) when it shouldn't have tried SHA at all.
        // 64-hex validation is the gate.
        RenderedScript.ShouldContain("^[0-9a-fA-F]{64}$",
            customMessage: "must regex-validate the fetched SHA as 64-hex before using — garbage HTML pages or partial responses must be rejected");
    }

    [Fact]
    public void Script_PostRestartVersionVerification_CatchesSilentMisinstall()
    {
        // The "service started AND healthcheck passed but wrong binary is
        // running" case — a rare but real edge (systemd started stale symlink).
        // We MUST compare reported version to target and fail if mismatch.
        // Post-Phase-1 this check runs in the scope (after restart), not in
        // the pre-scope section — the anchor string stays but position shifts.
        RenderedScript.ShouldContain("binary reports version",
            customMessage: "post-restart version-sanity probe must remain — catches silent partial upgrades");
        RenderedScript.ShouldContain("Treating as failure to avoid silent partial upgrades");
    }

    [Fact]
    public void Script_HealthcheckUrlIsResolvedFromTemplate_NotHardcoded()
    {
        // Audit H-14: healthcheck URL must be the resolved-from-env value,
        // not a literal hardcoded IP/port. BuildScript emits default
        // "http://127.0.0.1:8080/healthz" when env unset; curl should use
        // the HEALTHCHECK_URL variable (so an override also applies).
        RenderedScript.ShouldContain("HEALTHCHECK_URL=");
        RenderedScript.ShouldContain("curl -fsS --max-time 5 \"$HEALTHCHECK_URL\"",
            customMessage: "curl must read HEALTHCHECK_URL variable — hardcoded URL would ignore operator overrides");
    }

    [Fact]
    public void Script_ArchitectureBranchesCoverX64AndArm64()
    {
        // Every Linux agent we target is x64 or arm64. A typo in the case
        // branch would silently fall through to exit 1.
        RenderedScript.ShouldContain("linux-x64");
        RenderedScript.ShouldContain("linux-arm64");
        RenderedScript.ShouldContain("Unsupported architecture",
            customMessage: "unknown arch must still produce an actionable error, not silent fallthrough");
    }

    [Fact]
    public void Script_RidAssignedBeforeFirstExpansion_StrictModeSafe()
    {
        // Regression: DOWNLOAD_URL used to be assigned above the `case "$ARCH"`
        // arch-detection block. Under `set -euo pipefail`, bash expands
        // variables in double-quoted RHS immediately — so the rendered line
        //
        //     DOWNLOAD_URL="https://github.com/.../squid-tentacle-1.4.0-$RID.tar.gz"
        //
        // dereferenced $RID at assignment time, BEFORE the case block had a
        // chance to set it. Result: every Linux upgrade exited 1 with
        // `script.sh: line 25: RID: unbound variable` before touching disk.
        //
        // The rendered script must assign RID (in the arch case) before any
        // use of $RID — otherwise we reintroduce the exact production crash
        // the user reported.
        var firstAssignment = RenderedScript.IndexOf("RID=\"linux-", StringComparison.Ordinal);
        var firstExpansion = RenderedScript.IndexOf("$RID", StringComparison.Ordinal);

        firstAssignment.ShouldBeGreaterThan(-1, "script must assign RID in its arch-detection block");
        firstExpansion.ShouldBeGreaterThan(-1, "script must reference $RID when building the download URL");
        firstAssignment.ShouldBeLessThan(firstExpansion,
            "under `set -u`, $RID in a double-quoted assignment expands at that line — move the " +
            "case \"$ARCH\" block above DOWNLOAD_URL or every upgrade dies with 'RID: unbound variable'.");
    }

    // ── Phase 2 Part 2 — apt/yum/tarball method dispatch ──────────────────

    [Fact]
    public void Script_DispatchesApt_BeforeYum_BeforeTarball()
    {
        // Order matters: apt > yum > tarball matches Octopus's documented
        // preference. Each method's marker tag is unique enough to find.
        var aptIdx = RenderedScript.IndexOf("[upgrade-method:apt]", StringComparison.Ordinal);
        var yumIdx = RenderedScript.IndexOf("[upgrade-method:yum]", StringComparison.Ordinal);
        var tarIdx = RenderedScript.IndexOf("[upgrade-method:tarball]", StringComparison.Ordinal);

        aptIdx.ShouldBeGreaterThan(-1, "apt method snippet must be present");
        yumIdx.ShouldBeGreaterThan(-1, "yum method snippet must be present");
        tarIdx.ShouldBeGreaterThan(-1, "tarball method marker must be present");

        aptIdx.ShouldBeLessThan(yumIdx,
            "apt must be tried before yum — Octopus's documented order");
        yumIdx.ShouldBeLessThan(tarIdx,
            "yum must be tried before tarball fallback");
    }

    [Fact]
    public void Script_AptMethod_PinsTargetVersion()
    {
        // The apt install must be version-pinned so a misconfigured repo
        // can't silently install a different version than the one the
        // operator clicked Upgrade for.
        RenderedScript.ShouldContain("squid-tentacle=1.4.2",
            customMessage: "apt install must use pkg=version syntax for the operator-supplied target version");
        RenderedScript.ShouldContain("--allow-downgrades",
            customMessage: "apt must allow downgrades — the UI may legitimately ask to install an older version (operator-confirmed via AllowDowngrade flag in upgrade request)");
    }

    [Fact]
    public void Script_YumMethod_PinsTargetVersionAndPackagingRelease()
    {
        // RPM uses NVR (Name-Version-Release). Our RPM packaging release is
        // hardcoded to "-1" by publish-linux-packages.yml; the script must
        // match for `dnf install` to find the right package.
        RenderedScript.ShouldContain("squid-tentacle-1.4.2-1",
            customMessage: "yum install must use Name-Version-Release format pinning to packaging release '1'");
    }

    [Fact]
    public void Script_AptAndYumMethodSnippets_GateOnInstallOk()
    {
        // Each method snippet must short-circuit if a higher-priority method
        // already succeeded (set INSTALL_OK=1). Without this gate, all three
        // methods would run regardless and clobber each other's installs.
        var aptCount = CountOccurrences(RenderedScript, "[upgrade-method:apt]");
        var yumCount = CountOccurrences(RenderedScript, "[upgrade-method:yum]");

        // Each method's snippet starts with `if [ "$INSTALL_OK" != "1" ]`
        // followed shortly after by its log marker. We can't easily express
        // "the gate precedes the marker" without coupling to specific text
        // that might change — instead pin the gate string is present in the
        // overall script body multiple times (once per method).
        var gateOccurrences = CountOccurrences(RenderedScript, "$INSTALL_OK\" != \"1\"");
        gateOccurrences.ShouldBeGreaterThanOrEqualTo(3,
            "each method (apt/yum/tarball-marker) must guard on $INSTALL_OK to short-circuit if a prior method already succeeded");
    }

    [Fact]
    public void Script_AptAndYumMethods_RecordPreUpgradeVersion()
    {
        // For manual rollback, the script captures the pre-upgrade version
        // before installing — operator-visible in the ROLLBACK_NEEDED status.
        RenderedScript.ShouldContain("OLD_VERSION_APT=$(dpkg-query",
            customMessage: "apt method must capture pre-upgrade version via dpkg-query for rollback-instruction generation");
        RenderedScript.ShouldContain("OLD_VERSION_RPM=$(rpm -q squid-tentacle",
            customMessage: "yum method must capture pre-upgrade version via rpm -q for rollback-instruction generation");
    }

    [Fact]
    public void Script_OldVersionApt_SanitizedBeforeDownstreamUse()
    {
        // P0-F5 regression guard (2026-04-24 audit).
        //
        // Bug: OLD_VERSION_APT comes from `dpkg-query -W -f='${Version}'`
        // at runtime. For a healthy dpkg DB that's plain semver, but a
        // corrupted DB or a malicious package could surface a value
        // containing shell-unsafe bytes (whitespace, quotes, $, backticks,
        // newline, etc.). Pre-1.6.x fix, the raw value was embedded in:
        //
        //   1. Snapshot URL construction — inline regex guard existed,
        //      but only protected that path, left the VARIABLE tainted.
        //   2. `--setenv=OLD_VERSION_APT="$OLD_VERSION_APT"` in the
        //      systemd-run invocation. Whitespace breaks arg parsing,
        //      quotes break the flag boundary — scope either fails to
        //      start or enters with corrupt env.
        //   3. Phase B reads scope env and calls safe_version() — too
        //      late, scope already misparsed.
        //
        // Fix: sanitize IMMEDIATELY after the dpkg-query assignment —
        // before any downstream use — and REASSIGN the raw variable to
        // the "<none>" sentinel on bad input so every downstream path
        // (snapshot URL, scope env, Phase B) treats it as unknown.
        //
        // Three invariants pinned below:
        //   (a) The raw-reassignment sentinel appears in the script (proves
        //       the fix is present, not just a parallel *_SAFE variable).
        //   (b) The same strict whitelist regex appears in the apt method
        //       section (proves the sanitize check has teeth).
        //   (c) The warning echo that mentions sanitization exists, so
        //       operators see the log when the guard fires.

        RenderedScript.ShouldContain("OLD_VERSION_APT=\"<none>\"",
            customMessage:
                "The sanitize block must REASSIGN OLD_VERSION_APT (not just compute a parallel " +
                "*_SAFE variable). Scope env-pass references the raw $OLD_VERSION_APT name — a " +
                "parallel variable does nothing for that path. Using the `<none>` sentinel " +
                "matches dpkg-query's own empty-state output so downstream branches don't need " +
                "special-casing. See P0-F5 audit + the block in AptUpgradeMethod.cs right after " +
                "the dpkg-query capture.");

        RenderedScript.ShouldContain("OLD_VERSION_APT contains unexpected characters",
            customMessage:
                "Sanitize path must log a visible warning when it fires so operators can " +
                "correlate a disabled auto-rollback with the tainted dpkg value that caused " +
                "it. Silent sanitize is as bad as no sanitize for debugging.");

        // The whitelist regex — same shape as Phase B's safe_version() and the
        // snapshot-URL guard. Pinning the literal guarantees the regex is the
        // strict semver character class, not a looser `[^\s]+` or similar.
        RenderedScript.ShouldContain("'^[a-zA-Z0-9._~+-]+$'",
            customMessage:
                "whitelist regex must be the strict semver character class — " +
                "same as Phase B's safe_version() + the snapshot-URL guard. A looser " +
                "pattern (e.g. [^\\s]+) would admit URL-meta characters and re-expose the " +
                "injection surface this test exists to close.");
    }

    [Fact]
    public void Script_AptMethod_UsesTargetedUpdate_ImmuneToBrokenThirdPartyRepos()
    {
        // Post-1.4.1 production lesson: a user machine with an expired
        // v2raya.org GPG key made `apt-get update` exit non-zero, which in
        // turn made OUR upgrade fail — for a problem on an unrelated repo.
        // The targeted flags confine `update` to squid.list ONLY. This test
        // pins that presence at the rendered-script level so a refactor of
        // AptUpgradeMethod.cs can't silently revert to bare `apt-get update`.
        RenderedScript.ShouldContain("-o Dir::Etc::sourcelist=sources.list.d/squid.list",
            customMessage: "rendered apt method must include the targeted sourcelist scope — broken third-party repos must not break our upgrade");
        RenderedScript.ShouldContain("-o Acquire::http::Timeout=60",
            customMessage: "apt update timeout cap must appear in the final rendered script");
    }

    [Fact]
    public void Script_PhaseB_ConditionalSwap_BasedOnInstallMethod()
    {
        // tarball method does the mv-swap in Phase B (in scope); apt/yum
        // methods skip swap because dpkg/rpm already wrote the files.
        // Regression: if the swap block isn't gated on INSTALL_METHOD,
        // apt/yum installs would also try to mv from $EXTRACT (which
        // doesn't exist for those methods) and crash.
        RenderedScript.ShouldContain("if [ \"$INSTALL_METHOD\" = \"tarball\" ]; then",
            customMessage: "Phase B's swap block must gate on INSTALL_METHOD=tarball");
        RenderedScript.ShouldContain("No swap needed for INSTALL_METHOD=",
            customMessage: "apt/yum branch must explicitly log 'no swap needed' for clarity");
    }

    [Fact]
    public void Script_AptAndYumRollback_PrintsManualDowngradeCommand()
    {
        // apt/yum auto-rollback isn't implemented (Phase 2 Part 2 v1) —
        // status detail must contain the exact one-liner an operator can
        // copy-paste to recover.
        //
        // APT note: reprepro only indexes the latest version (single-
        // version-per-package-per-arch model, matches Octopus's
        // apt.octopus.com). `apt install --allow-downgrades squid-tentacle=OLD`
        // therefore fails post-upgrade — OLD is no longer in `stable`.
        // Fallback: pull the .deb from GitHub Releases direct (retained
        // per tag forever) + dpkg -i.
        //
        // YUM note: createrepo_c supports multi-version; we retain last 5
        // so `dnf downgrade` resolves natively within that window.
        RenderedScript.ShouldContain("curl -fsSLo /tmp/squid-tentacle-rollback.deb",
            customMessage: "apt rollback path must fetch the retained-per-tag .deb from GitHub Releases (reprepro's APT repo doesn't keep history)");
        RenderedScript.ShouldContain("dpkg -i /tmp/squid-tentacle-rollback.deb",
            customMessage: "apt rollback path must then dpkg -i the downloaded package");
        RenderedScript.ShouldContain("dnf downgrade -y squid-tentacle-",
            customMessage: "yum rollback path uses native `dnf downgrade` (createrepo_c keeps last 5 versions indexed)");
        RenderedScript.ShouldContain("ROLLBACK_NEEDED",
            customMessage: "apt/yum failure must use the ROLLBACK_NEEDED status (vs tarball's ROLLED_BACK) so FE can render the right CTA");
    }

    [Fact]
    public void Script_RollbackCommand_SanitizesOldVersionBeforeEmbedding()
    {
        // Audit J1: dpkg-query / rpm -q SHOULD return plain semver strings,
        // but a corrupted package DB could surface bytes with shell
        // metacharacters. If those bytes land in the DOWNGRADE_CMD string
        // that the server displays in the status detail, an operator who
        // copy-pastes the command could execute unintended shell (`;`, `&&`,
        // backticks, `$()`, etc.). The fix routes both OLD_VERSION_APT and
        // OLD_VERSION_RPM through a safe_version() helper that rejects
        // anything outside [A-Za-z0-9._~+-] — falling back to the
        // <previous-version> placeholder so the displayed command is benign
        // and obviously incomplete (operator notices + asks ops).
        //
        // Pin the sanitization layer exists and is applied to both variables
        // so a refactor that "simplifies" by inlining the raw variable back
        // into DOWNGRADE_CMD fails here.
        RenderedScript.ShouldContain("safe_version()",
            customMessage: "rollback command construction must route old-version strings through the safe_version() sanitizer — " +
                           "raw embedding of $OLD_VERSION_APT / $OLD_VERSION_RPM is a shell-injection risk for operator copy-paste");
        RenderedScript.ShouldContain("[a-zA-Z0-9._~+-]+",
            customMessage: "safe_version() must whitelist semver chars only; a permissive pattern defeats the hardening");
        RenderedScript.ShouldContain("OLD_VERSION_APT_SAFE=$(safe_version",
            customMessage: "the sanitized form must be what gets embedded into the apt DOWNGRADE_CMD (not the raw $OLD_VERSION_APT)");
        RenderedScript.ShouldContain("OLD_VERSION_RPM_SAFE=$(safe_version",
            customMessage: "the sanitized form must be what gets embedded into the yum DOWNGRADE_CMD (not the raw $OLD_VERSION_RPM)");
        RenderedScript.ShouldNotContain("${OLD_VERSION_APT:-<previous-version>}",
            customMessage: "the old direct-embedding pattern has been replaced by safe_version() — if this returns, the J1 shell-injection risk is back");
        RenderedScript.ShouldNotContain("${OLD_VERSION_RPM:-<previous-version>}",
            customMessage: "same as above for RPM");
    }

    [Fact]
    public void Script_StatusFile_IncludesSchemaV2Fields_ForStaleDetection()
    {
        // A2 (1.5.0): server distinguishes "upgrade legitimately in progress"
        // from "stale IN_PROGRESS left by a crashed script" using the
        // startedAt + schemaVersion fields. Renaming/removing either would
        // disable staleness detection silently — pin each field literally.
        RenderedScript.ShouldContain("\"schemaVersion\": 2",
            customMessage: "status JSON must declare schemaVersion=2 so UpgradeDispatchLockReconciler applies staleness detection");
        RenderedScript.ShouldContain("\"startedAt\": \"$STARTED_AT\"",
            customMessage: "status JSON must emit startedAt (immutable across write_status calls within one invocation) — reconciler keys off this to measure upgrade age");
        RenderedScript.ShouldContain("\"scriptPid\": $$",
            customMessage: "status JSON must include scriptPid for operator debugging (not currently consumed by server but recorded for post-mortem visibility)");
    }

    [Fact]
    public void Script_StartedAt_CapturedOnceAtScriptStart_NotPerWrite()
    {
        // startedAt must reflect "when this upgrade invocation began",
        // NOT "when write_status was last called" (that's what updatedAt
        // is for). Otherwise the staleness window re-starts on every
        // write and a stuck upgrade never looks stale.
        //
        // Pin: a single STARTED_AT assignment with the scope-phase-aware
        // fallback that re-uses the Phase A value in Phase B.
        RenderedScript.ShouldContain("STARTED_AT=\"${SQUID_UPGRADE_STARTED_AT:-$(date -u +",
            customMessage: "STARTED_AT must be captured once per invocation; scope phase inherits via SQUID_UPGRADE_STARTED_AT env var so both phases share the same startedAt");
    }

    [Fact]
    public void Script_ScopeDetach_PropagatesStartedAtThroughEnv()
    {
        // Scope re-exec runs the script fresh — without SQUID_UPGRADE_STARTED_AT
        // being propagated, Phase B would generate a NEW startedAt,
        // breaking the "total upgrade age" semantics the reconciler needs.
        RenderedScript.ShouldContain("--setenv=SQUID_UPGRADE_STARTED_AT=\"$STARTED_AT\"",
            customMessage: "Phase A must pass STARTED_AT to Phase B via env var so scope re-exec sees the same wall-clock start time");
    }

    [Fact]
    public void Script_HasStructuredEventLog_WithKeyTransitions()
    {
        // B1 (1.5.0): every key transition emits a JSONL event so the
        // server can stream progress to the UI. Pin each critical
        // transition by its kind tag so a refactor that drops any is
        // visible here immediately.
        RenderedScript.ShouldContain("EVENTS_FILE=\"$STATUS_DIR/upgrade-events.jsonl\"",
            customMessage: "events file path must match the CapabilitiesService reader's expectation");

        RenderedScript.ShouldContain("emit_event A start",
            customMessage: "must emit 'start' at Phase A entry (UI baseline event)");
        RenderedScript.ShouldContain("emit_event A disk-precheck-pass",
            customMessage: "disk check success must emit an event so UI shows progress past the pre-flight phase");
        RenderedScript.ShouldContain("emit_event A method-selected",
            customMessage: "method selection must emit an event so UI shows which path (apt/yum/tarball) was chosen");
        RenderedScript.ShouldContain("emit_event A scope-exec",
            customMessage: "scope detach must emit an event — this is the last thing UI sees before the ~20s Halibut gap");
        RenderedScript.ShouldContain("emit_event B swapped",
            customMessage: "Phase B must emit swapped event so UI knows binary is in place, only restart remaining");
        RenderedScript.ShouldContain("emit_event B restart-start",
            customMessage: "restart start event — operator sees the critical service-restart moment");
        RenderedScript.ShouldContain("emit_event B healthz-pass",
            customMessage: "health-check pass event — operator's confidence signal that new binary is alive");
        RenderedScript.ShouldContain("emit_event B success",
            customMessage: "terminal success event — UI can mark task green without waiting for status file");
    }

    [Fact]
    public void Script_EventsFile_TruncatedInPhaseAOnly_NotReResetInPhaseB()
    {
        // If Phase B truncated the events file on re-exec, all Phase A
        // events would disappear — UI would lose the early progress
        // narrative. Phase A truncates via `: > $EVENTS_FILE`; Phase B
        // only appends (via printf >> file).
        //
        // Direct `>` (no sudo) — the file is owned by $SERVICE_USER either
        // from a fresh create (bash redirect inherits the shell's euid) or
        // from a prior run's emit_event `>>` append. The pre-1.6.x code
        // used `sudo tee` which silently failed because /usr/bin/tee isn't
        // in the sudoers allowlist — events accumulated across runs, the
        // EVENTS_MAX=50 cap then turned emit_event into a no-op mid-upgrade
        // and the UI progress timeline froze.
        RenderedScript.ShouldContain("if [ -z \"${SQUID_UPGRADE_SCOPED:-}\" ]; then\n  mkdir -p \"$STATUS_DIR\"",
            customMessage: "events-file truncation must be gated on !SQUID_UPGRADE_SCOPED so Phase B doesn't reset Phase A's events");
        RenderedScript.ShouldContain(": > \"$EVENTS_FILE\"",
            customMessage: "Phase A truncate must use direct `>` redirect — `sudo tee` silently fails because tee isn't in sudoers, events then accumulate across runs until EVENTS_MAX caps emit_event to a no-op");
        RenderedScript.ShouldNotContain(": | sudo tee \"$EVENTS_FILE\"",
            customMessage: "stale pre-1.6.x truncate — `sudo tee` silently failed, leaving events.jsonl accumulating across runs");
    }

    [Fact]
    public void Script_EmitEvent_HasHardCapAgainstRunawayLoops()
    {
        // Defensive: if a future bug introduces a loop that keeps
        // emit_event-ing, we must bound disk usage. 50 events is
        // plenty for any legitimate upgrade (observed ~10 events
        // per apt-path run).
        RenderedScript.ShouldContain("EVENTS_MAX=50",
            customMessage: "emit_event must cap total events per upgrade to prevent a runaway loop from filling the disk");
    }

    [Fact]
    public void Script_EmitEvent_TerminalEventsBypassCap()
    {
        // P0-F4 regression guard (2026-04-24 audit).
        //
        // Bug: EVENTS_MAX=50 is a blanket cap in emit_event — once 50
        // events have been written, ALL subsequent emit_event calls
        // become no-ops, INCLUDING the terminal-state events operators
        // most need to see (success, rollback-*, *-fail, method-exhausted).
        //
        // Worst-case path that reaches the cap: apt-install fails (several
        // method-try events) → fallback to yum-install fails (more events)
        // → fallback to tarball succeeds-then-healthz-fail → rollback-start
        // → rollback-fail → rollback-critical-failed. Easily 40-60 events
        // across the dispatch path; in slow-network runs with extra retries
        // the count crosses 50 exactly before the rollback-* terminal
        // events land. UI timeline freezes at the worst possible moment —
        // operator sees "restart-start" but never the critical "rollback-
        // critical-failed" that tells them to manually intervene.
        //
        // Fix: the cap still applies to NORMAL events to bound disk use
        // under runaway loops, but a small list of explicitly-terminal
        // event kinds bypass it. These are the ones that MUST be emitted
        // for operator diagnosis regardless of how many journey events
        // preceded them.
        //
        // The terminal-kinds list here must stay in sync with
        // UPGRADE_EVENTS_TERMINAL_KINDS in SquidWeb/src/pages/
        // deploymentTargets/detail.tsx — FE uses the same set to stop
        // polling once a terminal event arrives.
        foreach (var terminalKind in new[]
        {
            "success",
            "rollback-ok",
            "rollback-fail",
            "rollback-critical-failed",
            "method-exhausted",
            "restart-fail",
            "healthz-fail"
        })
        {
            RenderedScript.ShouldContain(terminalKind,
                customMessage: $"terminal event kind '{terminalKind}' must appear in the script — " +
                               "either as a literal in the bypass-cap list or as an emit_event call site. " +
                               "The FE's UPGRADE_EVENTS_TERMINAL_KINDS set depends on these.");
        }

        // The bypass mechanism itself. We grep for a pattern that shows
        // emit_event branches on $kind before checking the cap. Specific
        // shape is flexible (case...esac or if [[ ]] or similar) — what
        // matters is that at least ONE of the terminal kinds appears
        // BEFORE the cap guard line, alongside the cap-applying logic.
        var capIdx = RenderedScript.IndexOf("\"$line_count\" -ge \"$EVENTS_MAX\"", StringComparison.Ordinal);
        capIdx.ShouldBeGreaterThan(-1,
            "cap guard must still be present — runaway-loop protection should not be removed");

        // Walk backward from the cap check to the top of emit_event and
        // verify at least one terminal-kind literal appears before the
        // cap. This is a soft check; exact shape is flexible.
        var emitStart = RenderedScript.LastIndexOf("emit_event() {", capIdx, StringComparison.Ordinal);
        emitStart.ShouldBeGreaterThan(-1, "emit_event function body not found");

        var preCapBody = RenderedScript.Substring(emitStart, capIdx - emitStart);
        var hasTerminalBypassBeforeCap = preCapBody.Contains("success")
            || preCapBody.Contains("rollback-")
            || preCapBody.Contains("method-exhausted")
            || preCapBody.Contains("terminal");
        hasTerminalBypassBeforeCap.ShouldBeTrue(
            customMessage:
                "emit_event must check for a terminal kind BEFORE the cap guard (so terminal " +
                "events can bypass the cap). Current emit_event body between function-start and " +
                "cap-check contains no terminal-event bypass — the fix from commit <this> has " +
                "been reverted. Symptom if this regresses: once the cap fires on the worst-case " +
                "path (apt fail → yum fail → tarball fail → rollback fail), operators never see " +
                "the rollback-critical-failed event telling them to manually intervene.");
    }

    [Fact]
    public void Script_CapturesPreUpgradeBaseline_BeforeMethodDispatch()
    {
        // C5 (1.5.x): snapshot agent's current version + healthz BEFORE
        // touching anything. Used in Phase B's failure-decision matrix
        // to disambiguate "new binary broke it" vs "was already broken".
        // Pin both captures so a refactor can't drop either.
        RenderedScript.ShouldContain("BASELINE_VERSION=$(timeout 5",
            customMessage: "must snapshot pre-upgrade version with bounded timeout (avoid hang on a wedged binary)");
        RenderedScript.ShouldContain("BASELINE_HEALTHZ=\"OK\"",
            customMessage: "must snapshot pre-upgrade healthz status (OK / FAIL) for Phase B's rollback decision");
        RenderedScript.ShouldContain("emit_event A baseline",
            customMessage: "baseline must be recorded as a structured event so operators see pre-upgrade state in the timeline");
    }

    [Fact]
    public void Script_PropagatesBaselineToScopePhase_ViaEnvVars()
    {
        // Same propagation pattern as STARTED_AT — Phase B re-execs the
        // script fresh, so without env-var passthrough Phase B would
        // recompute the baseline (which by then reflects the NEW binary's
        // state — wrong baseline, wrong rollback decision).
        RenderedScript.ShouldContain("--setenv=SQUID_UPGRADE_BASELINE_VERSION=\"$BASELINE_VERSION\"",
            customMessage: "Phase A must pass BASELINE_VERSION to Phase B via env var");
        RenderedScript.ShouldContain("--setenv=SQUID_UPGRADE_BASELINE_HEALTHZ=\"$BASELINE_HEALTHZ\"",
            customMessage: "Phase A must pass BASELINE_HEALTHZ to Phase B via env var");
    }

    [Fact]
    public void Script_PhaseB_AutoRollback_ExecutesSnapshotDpkgInstall_WhenSnapshotPresent()
    {
        // C2 (1.6.0): Phase B failure path now uses the snapshot .deb
        // (downloaded by C1 in Phase A) to auto-rollback via dpkg -i +
        // restart, BEFORE falling through to manual instructions. Pin
        // the gating + the dpkg invocation + the post-rollback health
        // verification + the success/failure branches.
        RenderedScript.ShouldContain("if [ \"$INSTALL_METHOD\" = \"apt\" ] && [ -n \"${SQUID_UPGRADE_ROLLBACK_SNAPSHOT:-}\" ] && [ -f \"$SQUID_UPGRADE_ROLLBACK_SNAPSHOT\" ]",
            customMessage: "auto-rollback gate: only when method=apt AND snapshot env var set AND snapshot file exists");

        RenderedScript.ShouldContain("sudo dpkg -i --force-downgrade \"$SQUID_UPGRADE_ROLLBACK_SNAPSHOT\"",
            customMessage: "rollback uses dpkg -i --force-downgrade — sudoers has matching wildcard rule");

        RenderedScript.ShouldContain("emit_event B rollback-start",
            customMessage: "rollback initiation must emit a structured event for UI timeline");
        RenderedScript.ShouldContain("emit_event B rollback-ok",
            customMessage: "successful rollback must emit terminal event so UI marks task as ROLLED_BACK (not stuck)");
        RenderedScript.ShouldContain("emit_event B rollback-fail",
            customMessage: "failed rollback must emit terminal event so UI escalates to manual intervention banner");
    }

    [Fact]
    public void Script_AutoRollback_PropagatesSnapshotPathThroughScopeEnv()
    {
        // Phase A captures SQUID_UPGRADE_ROLLBACK_SNAPSHOT; Phase B reads
        // it. Same env-passthrough pattern as STARTED_AT and BASELINE_*.
        // Without this propagation, Phase B's snapshot check would always
        // fail (env var not in scope) — auto-rollback would silently
        // never trigger.
        RenderedScript.ShouldContain("--setenv=SQUID_UPGRADE_ROLLBACK_SNAPSHOT=\"${SQUID_UPGRADE_ROLLBACK_SNAPSHOT:-}\"",
            customMessage: "snapshot path must propagate through systemd-run --setenv so Phase B sees it");
    }

    [Fact]
    public void Script_PhaseB_YumAutoRollback_UsesDnfDowngrade_WhenOldVersionAvailable()
    {
        // C3 (1.6.0): yum/dnf method's failure path uses dnf downgrade
        // (or yum downgrade if dnf isn't available — RHEL 7 et al.).
        // No snapshot needed — createrepo_c keeps last-5 versions
        // indexed, so dnf can resolve the previous version directly.
        // Pin the gate, the dnf invocation, and the dnf-vs-yum
        // resolution.
        RenderedScript.ShouldContain("if [ \"$INSTALL_METHOD\" = \"yum\" ] && [ -n \"${OLD_VERSION_RPM:-}\" ] && [ \"$OLD_VERSION_RPM\" != \"<none>\" ]",
            customMessage: "yum auto-rollback gate: only when method=yum AND we have a non-<none> old version to roll back to");

        RenderedScript.ShouldContain("if   command -v dnf >/dev/null 2>&1; then YUM_BIN_FOR_ROLLBACK=dnf",
            customMessage: "must prefer dnf over yum (modern RHEL 8+/Rocky/Alma/Fedora ship dnf as the default)");
        RenderedScript.ShouldContain("elif command -v yum >/dev/null 2>&1; then YUM_BIN_FOR_ROLLBACK=yum",
            customMessage: "must fall back to yum on systems where dnf isn't installed (RHEL 7)");

        RenderedScript.ShouldContain("sudo \"$YUM_BIN_FOR_ROLLBACK\" downgrade -y \"squid-tentacle-${OLD_VERSION_RPM}\"",
            customMessage: "rollback uses native dnf/yum downgrade — sudoers has matching wildcard rule");
    }

    [Fact]
    public void Script_YumAutoRollback_EmitsRollbackEventsForUI()
    {
        // Same event vocabulary as apt rollback so UI can render both
        // method paths through the same rendering code.
        var ymRollbackBlockStart = RenderedScript.IndexOf("if [ \"$INSTALL_METHOD\" = \"yum\" ]", StringComparison.Ordinal);
        var ymRollbackBlockEnd = RenderedScript.IndexOf("# Fall through to the manual-instruction block below.", ymRollbackBlockStart + 1, StringComparison.Ordinal);
        ymRollbackBlockStart.ShouldBeGreaterThan(-1, "yum rollback block must exist");
        ymRollbackBlockEnd.ShouldBeGreaterThan(ymRollbackBlockStart, "yum block must reach the fall-through marker");

        var ymBlock = RenderedScript.Substring(ymRollbackBlockStart, ymRollbackBlockEnd - ymRollbackBlockStart);

        ymBlock.ShouldContain("emit_event B rollback-start",
            customMessage: "yum rollback initiation event must be inside the yum block");
        ymBlock.ShouldContain("emit_event B rollback-ok",
            customMessage: "successful yum rollback must emit terminal event");
        ymBlock.ShouldContain("emit_event B rollback-fail",
            customMessage: "failed yum rollback must emit terminal event");
    }

    [Fact]
    public void Script_PhaseB_TruncatesLogFile_ForPerRunCapture()
    {
        // B4 (1.6.0): Phase B truncates /var/log/squid-tentacle-upgrade.log
        // at its entry so the server-exposed copy (read via Capabilities
        // metadata into a 50KB-capped buffer) only contains THIS run's
        // output. Before B4 the file appended forever — over time it
        // would bloat and pre-truncate useful info at the 50KB cap head.
        //
        // Pin the truncation so a refactor can't regress to append-only.
        RenderedScript.ShouldContain("sudo : > \"$LOG_FILE\"",
            customMessage: "Phase B must truncate the log file at its entry — B4 relies on per-run-scoped log content");
    }

    [Fact]
    public void Script_AutoRollback_CleansUpSnapshotOnSuccess()
    {
        // After a successful auto-rollback, the snapshot .deb has served
        // its purpose. Leaving it on disk would be a stale ~60MB blob
        // (and could confuse a future manual-debug session). Clean up
        // explicitly in the rollback-ok branch.
        RenderedScript.ShouldContain("sudo rm -f \"$SQUID_UPGRADE_ROLLBACK_SNAPSHOT\"",
            customMessage: "successful auto-rollback must remove the snapshot .deb to free disk + avoid stale-file confusion");
    }

    [Fact]
    public void Script_PhaseB_ConsultsBaselineBeforeRollback()
    {
        // The rollback path must check baseline state and emit a clear
        // event when the failure is likely environmental rather than
        // upgrade-caused. Removes operator ambiguity (and prevents
        // chasing phantom regressions).
        RenderedScript.ShouldContain("BASELINE_HEALTHZ_PRE=\"${SQUID_UPGRADE_BASELINE_HEALTHZ:-unknown}\"",
            customMessage: "Phase B rollback path must read the baseline env var");
        RenderedScript.ShouldContain("emit_event B baseline-was-fail",
            customMessage: "if baseline was FAIL, emit a distinct event so operator sees 'failure may be environmental' in the timeline");
        RenderedScript.ShouldContain("(was: $BASELINE_VERSION, healthz=$BASELINE_HEALTHZ_PRE)",
            customMessage: "ROLLED_BACK status detail must include the baseline so operator sees what 'previous version' actually was");
    }

    [Fact]
    public void Script_StatusFile_RecordsInstallMethod()
    {
        // The status file's installMethod field tells the server (via
        // Capabilities RPC + FE) which path the upgrade took. Useful for
        // operator-side post-mortem and for the UI to show the right
        // rollback hint when something goes wrong.
        RenderedScript.ShouldContain("\"installMethod\": \"${INSTALL_METHOD:-unknown}\"",
            customMessage: "status JSON must include installMethod so server can render method-specific UI hints");
    }

    [Fact]
    public void Script_BailsWithExit14_WhenNoMethodSucceeds()
    {
        // If apt/yum repos aren't configured AND the tarball download
        // fails (e.g., GitHub Releases unreachable from this network),
        // we must fail loudly rather than continue into the scope detach
        // with INSTALL_OK=0.
        RenderedScript.ShouldContain("No upgrade method succeeded",
            customMessage: "must explicitly say no method worked, not just exit silently");
        RenderedScript.ShouldContain("exit 14",
            customMessage: "exit 14 reserved for 'all upgrade methods exhausted' (documented in script header)");
    }

    [Fact]
    public void Script_SingleCleanupTrap_NotMultipleOverwrites()
    {
        // Audit H-12: previous version had two `trap '...' EXIT` statements,
        // the second overwriting the first. Now consolidated into `trap cleanup EXIT`.
        var trapEXITCount = CountOccurrences(RenderedScript, "trap cleanup EXIT");
        trapEXITCount.ShouldBe(1,
            "must have exactly one consolidated cleanup trap; the overwrite-pattern regression would bring back orphan-lock bugs");

        // No direct "trap 'inline-commands' EXIT" patterns should remain
        RenderedScript.ShouldNotContain("trap 'rm -rf",
            customMessage: "trap inline commands → fragile to future additions; use cleanup() function");
    }

    [Fact]
    public void Script_WriteStatus_MovesStatusFileWithoutSudoFirst()
    {
        // STATUS_DIR is owned by the service user on every install, so the
        // status file needs no privilege. The 'sudo mv' rule uses an argument
        // wildcard (/tmp/squid-upgrade-status.*) that sudo-rs rejects, so it
        // can only be the fallback — otherwise sudo-rs hosts lose every
        // IN_PROGRESS / FAILED status the pre-scope phase writes.
        RenderedScript.ShouldContain("mv \"$tmp\" \"$STATUS_FILE\" 2>/dev/null || sudo mv \"$tmp\" \"$STATUS_FILE\" 2>/dev/null || { rm -f \"$tmp\"; return; }",
            customMessage: "write_status must try an unprivileged mv before sudo mv");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string ResolveBash()
    {
        foreach (var candidate in new[] { "/bin/bash", "/usr/bin/bash", "/usr/local/bin/bash", "/opt/homebrew/bin/bash" })
        {
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunProcess(string file, string args)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        p.Start();
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(TimeSpan.FromSeconds(10));

        return (p.ExitCode, stdout, stderr);
    }

    // ── Graceful-stop migration + drain-exempt hand-off ─────────────────────

    [Fact]
    public void Script_DrainExemptMarker_NameMatchesAgentConstant_AndIsCreatedBeforeScopeExec()
    {
        // Producer (this script) / consumer (LocalScriptService drain) seam: the tracked upgrade
        // process outlives the agent restart it triggers, so the agent must be told to skip it.
        Squid.Tentacle.ScriptExecution.LocalScriptService.DrainExemptMarkerFileName.ShouldBe(".squid-drain-exempt");
        RenderedScript.ShouldContain($"\"$PWD/{Squid.Tentacle.ScriptExecution.LocalScriptService.DrainExemptMarkerFileName}\"");

        var marker = RenderedScript.IndexOf(": > \"$PWD/.squid-drain-exempt\"", StringComparison.Ordinal);
        var exec = RenderedScript.IndexOf("\n  sudo systemd-run --scope --collect", StringComparison.Ordinal);

        marker.ShouldBeGreaterThan(0);
        exec.ShouldBeGreaterThan(marker, "the marker must exist before the shell hands over to the scope (the tracked process then waits on sudo)");
    }

    [Fact]
    public void Script_GracefulStopDropIn_HasExpectedContentAndIsSoftFailing()
    {
        RenderedScript.ShouldContain("ensure_graceful_stop_dropin()");
        RenderedScript.ShouldContain("/etc/systemd/system/${SERVICE_NAME}.service.d");
        RenderedScript.ShouldContain("Wants=network-online.target");
        RenderedScript.ShouldContain("After=network-online.target");
        RenderedScript.ShouldContain("KillMode=mixed");
        RenderedScript.ShouldContain("sudo systemctl daemon-reload");
        RenderedScript.ShouldContain("emit_event B dropin-skipped", customMessage: "failure to write the drop-in must log + continue, never fail the upgrade");
        RenderedScript.ShouldContain("Graceful-stop drop-in already present", customMessage: "must be idempotent");
    }

    [Fact]
    public void Script_GracefulStopDropIn_IsAppliedAfterRestartSucceeded_AndBeforeTheTerminalSuccessEvent()
    {
        // The stop that performs this upgrade must run under the old settings (unchanged proven
        // behaviour); the drop-in takes effect for the next stop. The server reads the LAST event
        // as the outcome, so the drop-in's own event must precede the terminal `success` event.
        var restart = RenderedScript.IndexOf("timeout \"$RESTART_TIMEOUT_SECS\" \"${SVCCTL[@]}\" restart", StringComparison.Ordinal);
        var versionCheck = RenderedScript.IndexOf("RUNNING_VERSION=$(timeout 5", StringComparison.Ordinal);
        var call = RenderedScript.IndexOf("\n  ensure_graceful_stop_dropin\n", StringComparison.Ordinal);
        var successEvent = RenderedScript.IndexOf("emit_event B success ", StringComparison.Ordinal);
        var successStatus = RenderedScript.IndexOf("write_status \"SUCCESS\"", StringComparison.Ordinal);

        restart.ShouldBeGreaterThan(0);
        versionCheck.ShouldBeGreaterThan(restart);
        call.ShouldBeGreaterThan(versionCheck);
        successEvent.ShouldBeGreaterThan(call);
        successStatus.ShouldBeGreaterThan(call);
        CountOccurrences(RenderedScript, "ensure_graceful_stop_dropin\n").ShouldBe(1, "called exactly once, on the success path only");
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
