using System.Diagnostics;
using System.IO;
using System.Linq;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Services.Machines.Upgrade.Methods;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// Producer ⇿ consumer contract of the least-privilege layout, executed end to end with REAL text on both
/// sides: the server-rendered upgrade script (Phase B, as the unprivileged service user), a sudo stand-in
/// that enforces EXACTLY the rules of the shipped sudoers file (exact string match, helper = bare path, no
/// wildcards), and the real <c>upgrade-priv</c> helper. Only the system tools are recording stubs.
///
/// <para>A guard tested alone proves nothing: these tests would go red if the script called any sudo command
/// the sudoers file does not grant (it would hang on a password prompt on a real host), if it passed the
/// helper an argument the helper rejects, or if a flow stopped reaching the helper.</para>
///
/// <para>The tests rely on the test process not being root: Phase B then takes the "helper" branch exactly as
/// it does on a real least-privilege host.</para>
/// </summary>
public sealed class UpgradeLinuxPrivilegeContractTests : IDisposable
{
    private const string Target = "1.4.2";
    private const string Old = "1.4.1";

    private readonly string _root = Directory.CreateTempSubdirectory("squid-contract-").FullName;
    private readonly string _stubs, _opt, _tmp, _snap, _state, _bin, _dropins;
    private readonly string _log, _calls, _denied, _helper, _pkgHelper, _installDir, _statusFile, _sudoersFile;
    private bool _hostHasSetpriv = true;
    private string _mirror;
    private readonly Dictionary<string, string> _phaseAEnv = new();
    private string _conf => Path.Combine(_root, "conf");
    private string _sudoersPrerequisites;

    public UpgradeLinuxPrivilegeContractTests()
    {
        _stubs = Mk("stubs");
        _opt = Mk("opt");
        _tmp = Mk("tmp");
        _snap = Path.Combine(_root, "rollback");
        _state = Mk("state");
        _bin = Mk("bin");
        _dropins = Mk("dropins");
        _log = Path.Combine(_root, "upgrade.log");
        _calls = Path.Combine(_root, "calls.log");
        _denied = Path.Combine(_root, "denied.log");
        _installDir = Path.Combine(_opt, "squid-tentacle");
        _statusFile = Path.Combine(_state, "last-upgrade.json");
        _helper = Path.Combine(_root, "libexec", "upgrade-priv");
        _pkgHelper = Path.Combine(_root, "libexec", "package-install");
        _sudoersFile = Path.Combine(_root, "squid-tentacle-upgrade.sudoers");
        Directory.CreateDirectory(Path.GetDirectoryName(_helper)!);

        File.WriteAllText(_calls, "");
        File.WriteAllText(_denied, "");
        File.WriteAllText(_helper, PrivHelperSandbox.Transform(PrivilegeLayoutFiles.UpgradePrivResource, SandboxPaths()));
        File.SetUnixFileMode(_helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(_sudoersFile, InstalledSudoers());
        WriteStubs();
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // ── Scenarios ───────────────────────────────────────────────────────────

    [Fact]
    public void Apt_Success_NeedsOnlyTheGrantedHelperVerbs()
    {
        SetHealth("ok");

        var r = RunPhaseB("apt");

        r.ExitCode.ShouldBe(0, r.Output);
        Status().ShouldContain("\"status\": \"SUCCESS\"");
        NoDenied();
        Calls().ShouldBe("systemctl restart squid-tentacle\nsystemctl daemon-reload");
        File.Exists(Path.Combine(_dropins, "squid-tentacle.service.d", "squid-graceful-stop.conf")).ShouldBeTrue("the graceful-stop drop-in is applied through the helper");
        File.ReadAllText(_log).ShouldContain("In scope: continuing upgrade", Case.Insensitive);
    }

    [Fact]
    public void VersionedTarball_Success_RepointsCurrentWithoutAnyRootOperation()
    {
        SetHealth("ok");
        var old = NewVersionDir(Old);
        Directory.CreateSymbolicLink(Path.Combine(_installDir, "current"), old);

        var r = RunPhaseB("tarball", versioned: true, extract: NewExtract(Target), oldVerTarget: old);

        r.ExitCode.ShouldBe(0, r.Output);
        NoDenied();
        new FileInfo(Path.Combine(_installDir, "current")).LinkTarget.ShouldBe(Path.Combine(_installDir, "versions", Target));
        File.ReadAllText(Path.Combine(_installDir, "versions", Target, "Squid.Tentacle")).ShouldContain(Target);
        Calls().ShouldNotContain("flat", Case.Insensitive);
    }

    [Fact]
    public void FlatTarball_Success_SwapsThroughTheHelper_AndDiscardsTheBackup()
    {
        SetHealth("ok");
        NewFlatInstall(Old);

        var r = RunPhaseB("tarball", extract: NewExtract(Target));

        r.ExitCode.ShouldBe(0, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Target);
        Directory.Exists(_installDir + ".bak").ShouldBeFalse("flat-discard removes the backup after success");
        new FileInfo(Path.Combine(_bin, "squid-tentacle")).LinkTarget.ShouldBe(Path.Combine(_installDir, "squid-tentacle"), "link-bin points /usr/local/bin at the new install");
        Status().ShouldContain("\"status\": \"SUCCESS\"");
    }

    [Fact]
    public void FlatTarball_UnhealthyAfterRestart_RollsBackThroughTheHelper()
    {
        SetHealth("flat-old-only");
        NewFlatInstall(Old);

        var r = RunPhaseB("tarball", extract: NewExtract(Target));

        r.ExitCode.ShouldNotBe(0, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Old, Case.Insensitive);
        Directory.Exists(_installDir + ".bak").ShouldBeFalse("flat-restore moved the backup back");
        Status().ShouldContain("\"status\": \"ROLLED_BACK\"");
        Calls().ShouldContain("systemctl stop squid-tentacle", Case.Insensitive);
    }

    [Fact]
    public void Apt_UnhealthyAfterRestart_AppliesOnlyTheVerifiedRootOwnedSnapshot()
    {
        SetHealth("after-rollback");
        var deb = NewSnapshot(Old);

        var r = RunPhaseB("apt", snapshot: deb);

        NoDenied();
        Calls().ShouldContain($"dpkg -i --force-downgrade {deb}", Case.Insensitive);
        Status().ShouldContain("\"status\": \"ROLLED_BACK\"", Case.Insensitive, r.Output);
    }

    [Fact]
    public void Apt_UnhealthyAfterRestart_WithATamperedSnapshot_NeverRunsDpkg()
    {
        SetHealth("after-rollback");
        var deb = NewSnapshot(Old);
        File.WriteAllText(deb, "TAMPERED BY THE SERVICE USER");

        RunPhaseB("apt", snapshot: deb);

        NoDenied();
        Calls().ShouldNotContain("dpkg -i", Case.Insensitive);
    }

    [Fact]
    public void Yum_UnhealthyAfterRestart_DowngradesThroughTheHelper()
    {
        SetHealth("after-rollback");

        var r = RunPhaseB("yum");

        NoDenied();
        Calls().ShouldContain($"dnf downgrade -y squid-tentacle-{Old}-1", Case.Insensitive);
        Status().ShouldContain("\"status\": \"ROLLED_BACK\"", Case.Insensitive, r.Output);
    }

    // ── Phase A: scope detach (the old `exec sudo systemd-run ... *`) ──────────────────────────────────

    [Fact]
    public void PhaseA_HasAHelperLayoutBranch_BeforeTheLegacySystemdRunBranch()
    {
        var script = LinuxTentacleUpgradeStrategy.BuildScript(Target);
        var helperBranch = script.IndexOf("\n    sudo -n \"$UPGRADE_PRIV_HELPER\" scope-run \"squid-upgrade-$TARGET_VERSION-$$\" \"$SCOPED_SCRIPT\"", StringComparison.Ordinal);
        var legacyBranch = script.IndexOf("\n  sudo systemd-run --scope --collect --quiet", StringComparison.Ordinal);
        var probe = script.IndexOf("sudo -n \"$UPGRADE_PRIV_HELPER\" ping", StringComparison.Ordinal);

        probe.ShouldBeGreaterThan(-1, "the layout is decided by asking sudo itself (never a password prompt: -n)");
        helperBranch.ShouldBeGreaterThan(probe);
        legacyBranch.ShouldBeGreaterThan(helperBranch, "an old host (no helper) still takes the legacy branch, so its first upgrade works under the old sudoers");
    }

    [Fact]
    public void PhaseA_ScopedCopy_CarriesItsEnvironmentInsideTheScript_NotThroughTheHelper()
    {
        // The helper accepts only (unit, script): any caller-chosen environment would be an escalation vector.
        var script = LinuxTentacleUpgradeStrategy.BuildScript(Target);

        foreach (var name in new[] { "SQUID_UPGRADE_SCOPED", "SQUID_UPGRADE_STARTED_AT", "SQUID_UPGRADE_BASELINE_VERSION", "SQUID_UPGRADE_BASELINE_HEALTHZ", "SQUID_UPGRADE_ROLLBACK_SNAPSHOT", "SQUID_UPGRADE_KEEP_VERSIONS" })
            script.ShouldContain($"printf 'export {name}=", customMessage: $"{name} must reach the scoped copy");

        // Every variable the legacy branch passed with --setenv must also be exported in the helper branch.
        foreach (var name in new[] { "TARGET_VERSION", "INSTALL_DIR", "SERVICE_NAME", "SERVICE_USER", "HEALTHCHECK_URL", "STAGE", "EXTRACT", "STATUS_FILE", "STATUS_DIR", "LOCK_FILE", "INSTALL_METHOD", "OLD_VERSION_APT", "OLD_VERSION_RPM", "IS_VERSIONED", "OLD_VER_TARGET" })
        {
            script.ShouldContain($"--setenv={name}=", customMessage: $"legacy branch passes {name}");
            System.Text.RegularExpressions.Regex.IsMatch(script, $@"for scope_var in [^\n]*\b{name}\b").ShouldBeTrue($"helper branch exports {name}");
        }
    }

    // ── Root-owned flat install (apt-installed host falling back to a tarball) and a foreign TMPDIR ──────────────────

    private void ServeRelease(string version, bool corruptChecksum = false, bool publishChecksum = true, bool publishTarball = true)
    {
        var src = Path.Combine(_root, "served-src");
        Directory.CreateDirectory(src);
        Exe(Path.Combine(src, "Squid.Tentacle"), version);

        var tgz = Path.Combine(_root, "served.tgz");

        if (!publishTarball) return;

        using (var tar = Process.Start(new ProcessStartInfo("tar", $"czf \"{tgz}\" -C \"{src}\" .") { UseShellExecute = false })!) tar.WaitForExit();

        if (!publishChecksum) return;

        var hash = corruptChecksum ? new string('0', 64) : Run("shasum", $"-a 256 \"{tgz}\"").Split(' ')[0];
        File.WriteAllText(Path.Combine(_root, "served.sha256"), hash + "  served.tgz\n");
    }

    [Fact]
    public void RootOwnedFlatInstall_IsUpgradedByRootDownloadingTheReleaseItself()
    {
        SetHealth("ok");
        NewFlatInstall(Old);
        ServeRelease(Target);

        var r = RunPhaseB("tarball", extract: NewExtract("SERVICE-USER-CONTROLLED"), rootOwnedInstall: true);

        r.ExitCode.ShouldBe(0, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Target);
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldNotContain("SERVICE-USER-CONTROLLED", Case.Sensitive, "root must never install the service user's extract into a root-owned dir");
        File.ReadAllText(Path.Combine(_root, "curl.log")).ShouldContain($"/{Target}/squid-tentacle-{Target}-", Case.Sensitive);
        Directory.Exists(_installDir + ".bak").ShouldBeFalse("flat-discard removed the root-owned backup after success");
        Status().ShouldContain("\"status\": \"SUCCESS\"");
    }

    [Fact]
    public void RootOwnedFlatInstall_ChecksumMismatch_IsRejected_AndTheOldInstallKeepsRunning()
    {
        SetHealth("ok");
        NewFlatInstall(Old);
        ServeRelease(Target, corruptChecksum: true);

        var r = RunPhaseB("tarball", extract: NewExtract(Target), rootOwnedInstall: true);

        r.ExitCode.ShouldBe(7, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Old);
        Status().ShouldContain("\"status\": \"FAILED\"");
        Status().ShouldContain("SHA256 mismatch");
        Calls().ShouldNotContain("systemctl restart", Case.Sensitive, "a rejected download must never reach the service restart");
    }

    [Fact]
    public void RootOwnedFlatInstall_DownloadFailure_LeavesTheOldInstallRunning_AndReportsClearly()
    {
        SetHealth("ok");
        NewFlatInstall(Old);

        var r = RunPhaseB("tarball", extract: NewExtract(Target), rootOwnedInstall: true);

        r.ExitCode.ShouldBe(2, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Old);
        Directory.Exists(_installDir + ".bak").ShouldBeFalse();
        Status().ShouldContain("Download failed");
        Status().ShouldContain("download-base-url", Case.Sensitive);
        Calls().ShouldNotContain("systemctl restart", Case.Sensitive);
    }

    [Fact]
    public void FlatInstall_WorksWhenTheCallersTmpdirIsNotSlashTmp()
    {
        SetHealth("ok");
        NewFlatInstall(Old);
        var elsewhere = Mk("somewhere-else");
        var extract = Path.Combine(elsewhere, "squid-tentacle-upgrade-ZzZ999", "extract");
        Directory.CreateDirectory(extract);
        Exe(Path.Combine(extract, "Squid.Tentacle"), Target);

        var r = RunPhaseB("tarball", extract: extract, tmpdir: elsewhere);

        r.ExitCode.ShouldBe(0, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Target);
        Status().ShouldContain("\"status\": \"SUCCESS\"");
    }

    [Fact]
    public void RootOwnedFlatInstall_UnhealthyAfterRestart_RollsBackToTheRootOwnedBackup()
    {
        SetHealth("flat-old-only");
        NewFlatInstall(Old);
        ServeRelease(Target);

        var r = RunPhaseB("tarball", extract: NewExtract(Target), rootOwnedInstall: true);

        r.ExitCode.ShouldNotBe(0, r.Output);
        NoDenied();
        File.ReadAllText(Path.Combine(_installDir, "Squid.Tentacle")).ShouldContain(Old);
        Status().ShouldContain("\"status\": \"ROLLED_BACK\"");
    }

    // ── The vulnerability, reproduced and closed with the same sudo matcher ─────────────────────────────

    /// <summary>
    /// The reported escalation: the service user (i.e. any deployment script) runs
    /// <c>sudo systemd-run --scope --collect --quiet &lt;anything&gt;</c> and gets root. RED = the pre-fix grant
    /// lets it run (the planted script runs as root); GREEN = the shipped grant denies it and nothing runs.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnyCommandAsRootThroughSystemdRun_IsPossibleOnlyUnderTheLegacySudoers(bool legacyGrant)
    {
        if (legacyGrant) File.WriteAllText(_sudoersFile, LegacySudoers());

        var evil = Path.Combine(_tmp, "evil.sh");
        var pwned = Path.Combine(_root, "pwned");
        File.WriteAllText(evil, $"#!/bin/bash\necho ROOT=${{STUB_AS_ROOT:-no}} > {pwned}\n");

        var psi = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"sudo -n systemd-run --scope --collect --quiet /bin/bash {evil}");
        psi.Environment["PATH"] = _stubs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();

        if (legacyGrant)
        {
            File.Exists(pwned).ShouldBeTrue("the pre-fix grant lets the service user run an arbitrary script in a ROOT scope (vulnerability reproduced)");
            File.ReadAllText(pwned).Trim().ShouldBe("ROOT=1");
        }
        else
        {
            File.Exists(pwned).ShouldBeFalse("the shipped grant must refuse sudo systemd-run");
            p.ExitCode.ShouldNotBe(0);
            File.ReadAllText(_denied).ShouldContain("systemd-run");
        }
    }

    // ── Legacy host: the first upgrade runs under the OLD sudoers, then moves the host onto the new layout ─────

    [Fact]
    public void LegacyHost_FirstUpgradeWorksUnderTheOldSudoers_ThenTheHostIsOnTheLeastPrivilegeLayout()
    {
        SetHealth("ok");
        File.WriteAllText(_sudoersFile, LegacySudoers());
        File.Delete(_helper);
        Directory.CreateDirectory(Path.Combine(_state, "rollback"));
        File.WriteAllText(Path.Combine(_state, "rollback", "squid-tentacle_9.9.9_amd64.deb"), "planted by a deployment script");
        InstallStandalonePackageHelper();

        // 1) Phase A on the OLD host: no helper => the legacy `sudo systemd-run ... *` branch, which the old rule grants.
        var first = RunPhaseA();

        first.ExitCode.ShouldBe(0, first.Output);
        NoDenied();
        Calls().ShouldContain("--unit=squid-upgrade-1.4.2-", Case.Sensitive);
        Calls().ShouldContain("--setenv=SQUID_UPGRADE_SCOPED=1", Case.Sensitive);
        Status().ShouldContain("\"status\": \"SUCCESS\"");

        // 2) The root scope moved the host onto the new layout: helpers byte-exact, sudoers wildcard-free and granting the helper.
        File.ReadAllText(_helper).ShouldBe(PrivilegeLayoutFiles.UpgradePrivResource);
        File.Exists(_pkgHelper).ShouldBeFalse("the standalone package-install helper is no longer granted, so the refresh removes it: package installation goes through the upgrade-priv verb");
        File.ReadAllText(_sudoersFile).ShouldBe(InstalledSudoers());
        PrivilegeLayoutFiles.RuleCommands(File.ReadAllText(_sudoersFile)).Any(c => c.Contains("systemd-run") || c.Contains('*')).ShouldBeFalse("no generic-escalation or wildcard rule may survive the refresh");
        Directory.Exists(Path.Combine(_state, "rollback")).ShouldBeFalse("the service-owned rollback dir (feeding a root dpkg) is removed");
        File.Exists(_sudoersFile + ".pre-refresh").ShouldBeFalse();

        // 3) The NEXT upgrade of the same host takes the helper branch under the NEW sudoers, with no legacy rule left to lean on.
        //    (The refresh wrote the production helper text, whose /tmp, /opt, ... constants point outside the sandbox: re-apply the
        //    path-only test transform to the file the refresh produced.)
        File.WriteAllText(_helper, PrivHelperSandbox.Transform(File.ReadAllText(_helper), SandboxPaths()));
        File.WriteAllText(_calls, "");
        File.Delete(_statusFile);

        var second = RunPhaseA();

        second.ExitCode.ShouldBe(0, second.Output);
        NoDenied();
        Calls().ShouldContain("--reuid=", Case.Sensitive);
        Calls().ShouldNotContain("--setenv", Case.Sensitive);
        Status().ShouldContain("\"status\": \"SUCCESS\"");
    }

    [Fact]
    public void LegacyHost_WhenTheNewGrantCannotBeVerified_TheOldSudoersIsRestoredByteForByte()
    {
        SetHealth("ok");
        var legacy = LegacySudoers();
        File.WriteAllText(_sudoersFile, legacy);
        File.Delete(_helper);
        File.WriteAllText(Path.Combine(_root, "su-fails"), "");

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, "a refresh failure must never fail the upgrade itself\n" + r.Output);
        File.ReadAllText(_sudoersFile).ShouldBe(legacy, "the probe failed, so the host must keep the sudoers file it had");
        File.Exists(_sudoersFile + ".pre-refresh").ShouldBeFalse();
        File.ReadAllText(_log).ShouldContain("Could not move this host", Case.Sensitive);
    }

    /// <summary>
    /// The helper layout's scope needs setpriv to drop root's supplementary groups. A legacy host without it must NOT be moved
    /// onto a layout that cannot run: it keeps its sudoers byte-for-byte, gets no helpers, and this very upgrade still succeeds.
    /// </summary>
    [Fact]
    public void LegacyHost_WithoutSetpriv_KeepsTheLegacyLayout_AndStillUpgrades()
    {
        SetHealth("ok");
        _hostHasSetpriv = false;
        var legacy = LegacySudoers();
        File.WriteAllText(_sudoersFile, legacy);
        File.Delete(_helper);

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, r.Output);
        File.ReadAllText(_sudoersFile).ShouldBe(legacy);
        File.Exists(_helper).ShouldBeFalse("no helper may be installed on a host that cannot run it");
        File.Exists(_pkgHelper).ShouldBeFalse();
        File.ReadAllText(_log).ShouldContain("setpriv", Case.Sensitive);
        Status().ShouldContain("\"status\": \"SUCCESS\"");
    }

    // ── A refused scope hand-off reports FAILED at once (an exec'd shell is gone and could never write it) ──────────────────

    private string StatusCalls() => File.Exists(Path.Combine(_root, "status-calls.log")) ? File.ReadAllText(Path.Combine(_root, "status-calls.log")) : "";

    /// <summary>RED on the exec form: sudo/the helper refuses, the shell no longer exists, nothing is written and the status stays IN_PROGRESS.</summary>
    [Fact]
    public void HelperLayout_WhenScopeRunIsRefused_WritesFailedImmediately()
    {
        SetHealth("ok");
        File.WriteAllText(_helper, PrivHelperSandbox.Transform(PrivilegeLayoutFiles.UpgradePrivResource, SandboxPaths(), setpriv: false));

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(13, r.Output);
        StatusCalls().ShouldContain("FAILED upgrade-priv scope-run failed to launch", Case.Sensitive);
        Status().ShouldNotContain("SUCCESS");
    }

    [Fact]
    public void LegacyHost_WhenTheSudoScopeIsRefused_WritesFailedImmediately()
    {
        SetHealth("ok");
        File.WriteAllText(_sudoersFile, $"squid-tentacle ALL=(root) NOPASSWD: /bin/mkdir -p {_state}\n");
        File.Delete(_helper);

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(13, r.Output);
        StatusCalls().ShouldContain("FAILED systemd-run --scope failed to launch", Case.Sensitive);
    }

    /// <summary>The scope's own outcome passes through untouched: a scope that reported a terminal status is not overwritten with FAILED.</summary>
    [Fact]
    public void WhenTheScopeRanAndReportedItsOwnOutcome_ThatExitCodeIsKeptAndNoFailedIsWritten()
    {
        SetHealth("never");

        var r = RunPhaseA();

        r.ExitCode.ShouldNotBe(0, r.Output);
        r.ExitCode.ShouldNotBe(13, r.Output);
        StatusCalls().ShouldNotContain("FAILED", Case.Sensitive);
        Status().ShouldNotContain("IN_PROGRESS");
    }

    [Fact]
    public void ScopeHandoff_IsNotAnExec_AndKeepsTheStageDirForTheScope()
    {
        var script = LinuxTentacleUpgradeStrategy.BuildScript(Target);

        System.Text.RegularExpressions.Regex.IsMatch(script, @"(?m)^\s*exec sudo").ShouldBeFalse("after an exec the shell is gone and a refused hand-off can never write FAILED");
        script.ShouldContain("|| scope_rc=$?\n    finish_scope_handoff \"$scope_rc\" \"upgrade-priv scope-run\"", customMessage: "set -e would end the script before a bare $? is read");
        script.ShouldContain("|| scope_rc=$?\n  finish_scope_handoff \"$scope_rc\" \"systemd-run --scope\"");
        script.IndexOf("trap - EXIT", StringComparison.Ordinal).ShouldBeGreaterThan(-1, "an exec never ran the stage-cleanup trap; the non-exec hand-off must not run it either: Phase B extracts from the stage dir");
    }

    [Fact]
    public void LeastPrivilegeHost_PhaseA_DetachesThroughTheHelper_AndTheExportedEnvironmentIsEnoughForPhaseB()
    {
        SetHealth("ok");

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, r.Output);
        NoDenied();
        Calls().ShouldContain($"--reuid={Run("id", "-u")} --regid={Run("id", "-g")} --clear-groups /bin/bash ", Case.Sensitive);
        Calls().ShouldNotContain("--setenv", Case.Sensitive);
        Status().ShouldContain("\"status\": \"SUCCESS\"");
    }

    // ── Files the Tentacle (service user) reads after an upgrade: same owner/mode as before this change, on every path ──
    // Regression: a root scope that skipped the chown left last-upgrade.json root:root 0600, so the Tentacle's status read
    // failed with "Permission denied" (real-systemd E2E). Main's contract: the script (root scope: chown; service-user scope:
    // already ours) leaves the file owned by the service user, mode 0600 (from mktemp), after EVERY write.

    private string ChownLog() => File.Exists(Path.Combine(_root, "chown.log")) ? File.ReadAllText(Path.Combine(_root, "chown.log")) : "";

    private void AssertStatusFileOwnedByServiceUser(string finalStatus)
    {
        var lines = ChownLog().Split('\n').Where(l => l.StartsWith($"chown squid-tentacle:squid-tentacle {_statusFile} ", StringComparison.Ordinal)).ToList();

        lines.ShouldNotBeEmpty("root scope wrote last-upgrade.json (root-owned 0600) and never chowned it to the service user: the Tentacle cannot read the outcome");
        lines.Last().ShouldContain($"\"status\": \"{finalStatus}\"", Case.Sensitive, "the LAST status written must be followed by a chown");
        File.GetUnixFileMode(_statusFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite, "mktemp mode, unchanged from before this change");
    }

    [Fact]
    public void RootScope_Success_LeavesTheStatusFileChownedToTheServiceUser()
    {
        SetHealth("ok");

        RunPhaseB("apt", asRoot: true).ExitCode.ShouldBe(0);

        AssertStatusFileOwnedByServiceUser("SUCCESS");
    }

    [Fact]
    public void RootScope_VersionedSuccess_LeavesTheStatusFileChownedToTheServiceUser()
    {
        SetHealth("ok");
        var old = NewVersionDir(Old);
        Directory.CreateSymbolicLink(Path.Combine(_installDir, "current"), old);

        RunPhaseB("tarball", versioned: true, extract: NewExtract(Target), oldVerTarget: old, asRoot: true).ExitCode.ShouldBe(0);

        AssertStatusFileOwnedByServiceUser("SUCCESS");
    }

    [Fact]
    public void RootScope_Rollback_LeavesTheStatusFileChownedToTheServiceUser()
    {
        SetHealth("flat-old-only");
        NewFlatInstall(Old);

        RunPhaseB("tarball", extract: NewExtract(Target), asRoot: true).ExitCode.ShouldNotBe(0);

        AssertStatusFileOwnedByServiceUser("ROLLED_BACK");
    }

    [Fact]
    public void RootScope_CriticalFailure_LeavesTheStatusFileChownedToTheServiceUser()
    {
        SetHealth("never");
        NewFlatInstall(Old);

        RunPhaseB("tarball", extract: NewExtract(Target), asRoot: true).ExitCode.ShouldBe(9);

        AssertStatusFileOwnedByServiceUser("ROLLBACK_CRITICAL_FAILED");
    }

    [Fact]
    public void HelperScope_FilesTheTentacleReads_AreOwnedByTheServiceUser_AndReadableAsBefore()
    {
        SetHealth("ok");

        RunPhaseB("apt").ExitCode.ShouldBe(0);

        // We ARE the service user in this scope: everything we write is ours. Modes must match the root scope's (status 0600 from mktemp;
        // events + upgrade log world-readable, as the Tentacle's capabilities read needs).
        File.GetUnixFileMode(_statusFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        ChownLog().ShouldNotContain(_statusFile, Case.Sensitive, "no chown is attempted (and none is granted) for a file the service user already owns");

        var events = Path.Combine(_state, "upgrade-events.jsonl");
        File.Exists(events).ShouldBeTrue();
        (File.GetUnixFileMode(events) & UnixFileMode.OtherRead).ShouldBe(UnixFileMode.OtherRead);
        (File.GetUnixFileMode(_log) & UnixFileMode.OtherRead).ShouldBe(UnixFileMode.OtherRead);
        File.Exists(Path.Combine(_state, "upgrade.lock")).ShouldBeFalse("the lock file is Phase A's and is untouched by Phase B");
    }

    // ── A refresh that does not complete leaves the host exactly as it was ───────────────────────────────────────

    private string Events() => File.Exists(Path.Combine(_state, "upgrade-events.jsonl")) ? File.ReadAllText(Path.Combine(_state, "upgrade-events.jsonl")) : "";

    /// <summary>
    /// The refresh installs the helper BEFORE it can ask sudo whether the new grant works. When the check fails the old sudoers
    /// comes back; the helper must go too, and the host's working apt/dnf path (the standalone helper its old sudoers grants) must
    /// still install the next upgrade. RED = the helper stays behind and the next server call chooses the path by file existence.
    /// </summary>
    [Theory]
    [InlineData("grant-not-verified")]
    [InlineData("visudo-rejects-the-file")]
    public void LegacyHost_WhenTheRefreshFails_LeavesNoHelperBehind_AndTheOldAptPathStillWorks(string failure)
    {
        SetHealth("ok");
        var legacy = LegacySudoers();
        File.WriteAllText(_sudoersFile, legacy);
        File.Delete(_helper);
        InstallStandalonePackageHelper();
        var standalone = File.ReadAllText(_pkgHelper);
        File.WriteAllText(Path.Combine(_root, failure == "grant-not-verified" ? "su-fails" : "visudo-fails"), "");

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, "a refresh failure must never fail the upgrade itself\n" + r.Output);
        File.ReadAllText(_sudoersFile).ShouldBe(legacy);
        File.Exists(_helper).ShouldBeFalse("the helper the failed refresh installed must not stay behind");
        File.Exists(_helper + ".pre-refresh").ShouldBeFalse();
        File.ReadAllText(_pkgHelper).ShouldBe(standalone, "the standalone helper the old sudoers grants must be untouched");
        Events().ShouldContain("privilege-layout-skipped", Case.Sensitive);
        Events().ShouldNotContain("privilege-layout-refreshed", Case.Sensitive);

        // The NEXT upgrade (a fresh server call, as the working host would get it): installs through the still-granted standalone helper.
        File.WriteAllText(_calls, "");
        var next = RunSnippet(new AptUpgradeMethod().RenderDetectAndInstall(Target));

        Installed(next.Output).ShouldBeTrue(next.Output);
        NoDenied();
        Calls().ShouldEndWith(AptInstallCall);
        next.Output.ShouldContain("(package-install helper)", Case.Sensitive);
    }

    // ── The root-run refresh persists the server's mirror and the Tentacle's proxy for the root-owned tarball download ────────

    private (int ExitCode, string Output) RunPrivHelper(params string[] args)
    {
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _root };
        psi.ArgumentList.Add(_helper);

        foreach (var a in args) psi.ArgumentList.Add(a);

        psi.Environment["PATH"] = _stubs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["SUDO_UID"] = Run("id", "-u");
        psi.Environment["SUDO_GID"] = Run("id", "-g");

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit(TimeSpan.FromSeconds(60)).ShouldBeTrue();

        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private void LegacyHostFirstUpgrade()
    {
        SetHealth("ok");
        File.WriteAllText(_sudoersFile, LegacySudoers());
        File.Delete(_helper);
    }

    /// <summary>
    /// Producer (the real upgrade script, root scope, legacy host) to consumer (the real helper it just installed): the mirror the server
    /// rendered and the validated proxy of the Tentacle's own environment must reach root's download, which cannot see either by itself.
    /// </summary>
    [Fact]
    public void LegacyHost_FirstUpgrade_PersistsTheMirrorAndProxy_ThatTheRootOwnedDownloadThenUses()
    {
        LegacyHostFirstUpgrade();
        _mirror = "https://mirror.example.internal/squid";
        _phaseAEnv["https_proxy"] = "http://proxy.corp:3128";
        _phaseAEnv["http_proxy"] = "http://x;id";

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, r.Output);
        Calls().ShouldContain("--setenv=SQUID_UPGRADE_PROXY_ENV=https_proxy=http://proxy.corp:3128", Case.Sensitive);
        Calls().ShouldNotContain("x;id", Case.Sensitive);
        File.ReadAllText(Path.Combine(_conf, "download-base-url")).ShouldBe("https://mirror.example.internal/squid\n");
        File.ReadAllText(Path.Combine(_conf, "proxy.env")).ShouldBe("https_proxy=http://proxy.corp:3128\n");
        (File.GetUnixFileMode(_conf) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)).ShouldBe((UnixFileMode)0, "the config dir must be root-only");

        // Consumer: the helper the refresh wrote (path constants re-pointed at the sandbox) downloads for a root-owned install.
        File.WriteAllText(_helper, PrivHelperSandbox.Transform(File.ReadAllText(_helper), SandboxPaths()));
        NewFlatInstall(Old);
        ServeRelease(Target);

        var download = RunPrivHelper("flat-install-release", _installDir, Target);

        download.ExitCode.ShouldBe(0, download.Output);
        var log = File.ReadAllText(Path.Combine(_root, "curl.log"));
        log.ShouldContain($"https://mirror.example.internal/squid/{Target}/squid-tentacle-{Target}-", Case.Sensitive);
        log.ShouldContain("proxy=http://proxy.corp:3128", Case.Sensitive);
    }

    [Fact]
    public void LegacyHost_FirstUpgrade_WithNothingToPersist_CreatesNoConfigDir()
    {
        LegacyHostFirstUpgrade();

        RunPhaseA().ExitCode.ShouldBe(0);

        Directory.Exists(_conf).ShouldBeFalse();
    }

    [Fact]
    public void LegacyHost_FirstUpgrade_NeverPersistsAMirrorTheHelperWouldReject()
    {
        LegacyHostFirstUpgrade();
        _mirror = "https://mirror.example.internal/x;id";

        RunPhaseA().ExitCode.ShouldBe(0);

        File.Exists(Path.Combine(_conf, "download-base-url")).ShouldBeFalse("the helper rejects this URL (exit 65): persisting it would break every root-owned tarball upgrade");
    }

    [Fact]
    public void LegacyHost_WhenTheRefreshFails_PersistsNothing()
    {
        LegacyHostFirstUpgrade();
        _mirror = "https://mirror.example.internal/squid";
        File.WriteAllText(Path.Combine(_root, "su-fails"), "");

        RunPhaseA().ExitCode.ShouldBe(0);

        Directory.Exists(_conf).ShouldBeFalse("a host that was not moved keeps using what it used before");
    }

    [Fact]
    public void LegacyHost_WhenTheRefreshFails_AHelperThatWasThereBeforeIsPutBackByteForByte()
    {
        SetHealth("ok");
        var legacy = LegacySudoers();
        File.WriteAllText(_sudoersFile, legacy);
        File.WriteAllText(_helper, "#!/bin/sh\n# a helper that was already on the host\n");
        File.SetUnixFileMode(_helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(_root, "su-fails"), "");

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, r.Output);
        File.ReadAllText(_helper).ShouldBe("#!/bin/sh\n# a helper that was already on the host\n");
        File.Exists(_helper + ".pre-refresh").ShouldBeFalse();
        File.ReadAllText(_sudoersFile).ShouldBe(legacy);
    }

    /// <summary>
    /// RED on the earlier code: with no /etc/sudoers.d or no visudo the refresh returned 0, so the upgrade announced
    /// "privilege-layout-refreshed" for a host it never moved and replaced the apt rollback snapshot.
    /// </summary>
    [Theory]
    [InlineData("[ -d {ROOT}/no-such-sudoers-dir ] && command -v visudo")]
    [InlineData("[ -d {ROOT} ] && command -v visudo-is-not-installed")]
    public void LegacyHost_WithoutSudoersDirOrVisudo_ReportsTheRefreshAsSkipped_NotAsDone(string prerequisites)
    {
        SetHealth("ok");
        _sudoersPrerequisites = prerequisites.Replace("{ROOT}", _root, StringComparison.Ordinal);
        var legacy = LegacySudoers();
        File.WriteAllText(_sudoersFile, legacy);
        File.Delete(_helper);

        var r = RunPhaseA();

        r.ExitCode.ShouldBe(0, r.Output);
        Events().ShouldContain("privilege-layout-skipped", Case.Sensitive);
        Events().ShouldNotContain("privilege-layout-refreshed", Case.Sensitive);
        File.Exists(_helper).ShouldBeFalse("nothing may be installed when the refresh cannot run");
        File.ReadAllText(_sudoersFile).ShouldBe(legacy);
        File.ReadAllText(_log).ShouldContain("Could not move this host", Case.Sensitive);
    }

    // ── Package installation in Phase A: through the upgrade-priv verb, never by the existence of a helper FILE ────────────

    private const string ProductionPkgHelper = "/usr/libexec/squid-tentacle/package-install";

    /// <summary>The standalone helper as a legacy / earlier-helper-layout host has it, with its PATH pointed at the recording stubs.</summary>
    private void InstallStandalonePackageHelper()
    {
        File.WriteAllText(_pkgHelper, PrivilegeLayoutFiles.PackageInstallResource.Replace("SAFE_PATH=/usr/sbin:/usr/bin:/sbin:/bin\n", $"SAFE_PATH={_stubs}:/usr/sbin:/usr/bin:/sbin:/bin\n", StringComparison.Ordinal));
        File.SetUnixFileMode(_pkgHelper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private (int ExitCode, string Output) RunSnippet(string snippet)
    {
        var aptList = Path.Combine(_root, "squid.list");
        var yumRepo = Path.Combine(_root, "squid-tentacle.repo");
        File.WriteAllText(aptList, "");
        File.WriteAllText(yumRepo, "");

        snippet = snippet
            .Replace("/etc/apt/sources.list.d/squid.list", aptList, StringComparison.Ordinal)
            .Replace("/etc/yum.repos.d/squid-tentacle.repo", yumRepo, StringComparison.Ordinal)
            .Replace("command -v fuser >/dev/null 2>&1", "false", StringComparison.Ordinal)
            .Replace(LinuxUpgradePrivHelper.FilePath, _helper, StringComparison.Ordinal)
            .Replace(ProductionPkgHelper, _pkgHelper, StringComparison.Ordinal);

        var path = Path.Combine(_root, "snippet.sh");
        File.WriteAllText(path, snippet);

        var psi = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _root };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"set -euo pipefail; INSTALL_OK=0; INSTALL_METHOD=''; OLD_VERSION_APT=''; OLD_VERSION_RPM=''; . '{path}'; echo SNIPPET_INSTALL_OK=$INSTALL_OK");
        psi.Environment["PATH"] = _stubs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            p.Kill(true);
            Assert.Fail("the snippet did not finish within 60s (a sudo prompt?)\n" + stdout.Result + stderr.Result);
        }

        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private static bool Installed(string output) => output.Contains("SNIPPET_INSTALL_OK=1", StringComparison.Ordinal);

    private const string AptInstallCall = "apt-get install -y --allow-downgrades -o Acquire::http::Timeout=120 -o Acquire::Retries=1 squid-tentacle=" + Target;

    [Fact]
    public void AptSnippet_OnTheNewLayout_InstallsThroughTheUpgradePrivVerb_AndAsksSudoForNothingElse()
    {
        var r = RunSnippet(new AptUpgradeMethod().RenderDetectAndInstall(Target));

        r.ExitCode.ShouldBe(0, r.Output);
        Installed(r.Output).ShouldBeTrue(r.Output);
        NoDenied();
        Calls().ShouldEndWith(AptInstallCall);
        r.Output.ShouldContain("upgrade-priv package-install", Case.Sensitive);
    }

    [Fact]
    public void YumSnippet_OnTheNewLayout_InstallsThroughTheUpgradePrivVerb_AndAsksSudoForNothingElse()
    {
        var r = RunSnippet(new YumUpgradeMethod().RenderDetectAndInstall(Target));

        r.ExitCode.ShouldBe(0, r.Output);
        Installed(r.Output).ShouldBeTrue(r.Output);
        NoDenied();
        Calls().ShouldBe($"dnf install -y squid-tentacle-{Target}-1");
    }

    /// <summary>1.9.9-1.9.12 installers: the standalone helper is granted, there is no upgrade-priv helper. The server keeps using it.</summary>
    [Theory]
    [InlineData("apt")]
    [InlineData("yum")]
    public void Snippet_OnAHostWhoseSudoersGrantsOnlyTheStandaloneHelper_StillUsesIt(string method)
    {
        File.WriteAllText(_sudoersFile, LegacySudoers());
        File.Delete(_helper);
        InstallStandalonePackageHelper();

        var r = RunSnippet(method == "apt" ? new AptUpgradeMethod().RenderDetectAndInstall(Target) : new YumUpgradeMethod().RenderDetectAndInstall(Target));

        Installed(r.Output).ShouldBeTrue(r.Output);
        NoDenied();
        r.Output.ShouldContain("package-install helper", Case.Sensitive);
    }

    /// <summary>A host whose upgrade-priv helper predates the package-install verb (ping /1) but whose sudoers still grants the standalone helper.</summary>
    [Fact]
    public void AptSnippet_WithAnUpgradePrivThatLacksThePackageInstallVerb_FallsBackToTheGrantedStandaloneHelper()
    {
        File.WriteAllText(_helper, File.ReadAllText(_helper).Replace("squid-tentacle-upgrade-priv/2", "squid-tentacle-upgrade-priv/1", StringComparison.Ordinal));
        File.WriteAllText(_sudoersFile, $"squid-tentacle ALL=(root) NOPASSWD: {_helper}\nsquid-tentacle ALL=(root) NOPASSWD: {_pkgHelper}\n");
        InstallStandalonePackageHelper();

        var r = RunSnippet(new AptUpgradeMethod().RenderDetectAndInstall(Target));

        Installed(r.Output).ShouldBeTrue(r.Output);
        NoDenied();
        r.Output.ShouldContain("(package-install helper)", Case.Sensitive);
    }

    /// <summary>
    /// A helper FILE that sudo does not grant must never be called: after a failed layout refresh the old sudoers is back but the
    /// files could still be on disk, and a call to an ungranted helper loses the apt/dnf path that still works.
    /// </summary>
    [Theory]
    [InlineData("apt")]
    [InlineData("yum")]
    public void Snippet_NeverCallsAHelperFileThatSudoDoesNotGrant(string method)
    {
        File.WriteAllText(_sudoersFile, $"squid-tentacle ALL=(root) NOPASSWD: /bin/mkdir -p {_state}\n");
        InstallStandalonePackageHelper();

        var r = RunSnippet(method == "apt" ? new AptUpgradeMethod().RenderDetectAndInstall(Target) : new YumUpgradeMethod().RenderDetectAndInstall(Target));

        var denied = File.ReadAllText(_denied);

        denied.ShouldNotContain(_pkgHelper, Case.Sensitive, "the standalone helper file exists but is not granted: it must not be called");
        denied.ShouldNotContain("package-install", Case.Sensitive);
        Calls().ShouldBe("", "nothing may reach a package manager when nothing is granted");
        Installed(r.Output).ShouldBeFalse();
    }

    // The 1.9.9-1.9.12 server's install block, verbatim (AptUpgradeMethod / YumUpgradeMethod at e8c00c50): it knows only the standalone helper and the raw wildcard commands.
    private const string OldServerAptBlock = """
        if [ -x "/usr/libexec/squid-tentacle/package-install" ]; then
          if sudo -n "/usr/libexec/squid-tentacle/package-install" apt "1.4.2"; then
            INSTALL_OK=1
          fi
        else
          if sudo apt-get update -qq \
                 -o Dir::Etc::sourcelist=sources.list.d/squid.list \
                 -o Dir::Etc::sourceparts=- \
                 -o APT::Get::List-Cleanup=0 \
                 -o Acquire::http::Timeout=60 \
                 -o Acquire::Retries=1 \
              && sudo apt-get install -y --allow-downgrades \
                     -o Acquire::http::Timeout=120 \
                     -o Acquire::Retries=1 \
                     "squid-tentacle=1.4.2"; then
            INSTALL_OK=1
          fi
        fi
        """;

    private const string OldServerYumBlock = """
        if [ -x "/usr/libexec/squid-tentacle/package-install" ]; then
          if sudo -n "/usr/libexec/squid-tentacle/package-install" dnf "1.4.2-1"; then
            INSTALL_OK=1
          fi
        else
          if sudo dnf install -y "squid-tentacle-1.4.2-1"; then
            INSTALL_OK=1
          fi
        fi
        """;

    /// <summary>
    /// The reported hazard. An OLD server asks for the standalone package-install helper and, once it "worked", for sudo systemd-run
    /// (which the helper layout never grants). If the layout still granted the helper, the old server installs the NEW package and
    /// then fails at the scope hand-off: new binary on disk, service not restarted, status IN_PROGRESS. RED = the earlier layout
    /// (helper granted) lets the old install block run; GREEN = the layout fails it BEFORE any package manager runs.
    /// </summary>
    [Theory]
    [InlineData("apt", true, false)]
    [InlineData("yum", true, false)]
    [InlineData("apt", false, false)]
    [InlineData("yum", false, false)]
    [InlineData("apt", false, true)]
    [InlineData("yum", false, true)]
    public void OldServer_AgainstTheHelperLayout_InstallsThePackageOnlyIfTheLayoutStillGrantsTheStandaloneHelper(string method, bool earlierLayoutGrantsStandaloneHelper, bool staleHelperFileOnDisk)
    {
        File.WriteAllText(_sudoersFile, earlierLayoutGrantsStandaloneHelper ? $"squid-tentacle ALL=(root) NOPASSWD: {_pkgHelper}\nsquid-tentacle ALL=(root) NOPASSWD: {_helper}\n" : InstalledSudoers());

        if (earlierLayoutGrantsStandaloneHelper || staleHelperFileOnDisk) InstallStandalonePackageHelper();

        var r = RunSnippet(method == "apt" ? OldServerAptBlock : OldServerYumBlock);

        if (earlierLayoutGrantsStandaloneHelper)
        {
            Installed(r.Output).ShouldBeTrue("reproduced: an old server installs the new package through the still-granted helper\n" + r.Output);
            Calls().ShouldContain(method == "apt" ? "apt-get install" : "dnf install", Case.Sensitive);
        }
        else
        {
            Installed(r.Output).ShouldBeFalse(r.Output);
            Calls().ShouldBe("", "an old server must fail BEFORE any package manager runs: nothing on disk changes");
            // The command the old block asked for was refused by sudo: the raw wildcard command, or the stale helper FILE it found (a file is no grant).
            File.ReadAllText(_denied).ShouldContain(staleHelperFileOnDisk ? _pkgHelper : method == "apt" ? "apt-get update" : "dnf install", Case.Sensitive);
        }
    }

    // ── Static producer/consumer pins ───────────────────────────────────────

    [Fact]
    public void EveryHelperVerbTheScriptsCall_ExistsInTheHelper()
    {
        var script = LinuxTentacleUpgradeStrategy.BuildScript(Target);
        var apt = new AptUpgradeMethod().RenderDetectAndInstall(Target);
        var helper = PrivilegeLayoutFiles.UpgradePrivResource;

        var callPattern = $@"(?:run_priv|\$UPGRADE_PRIV_HELPER""|{System.Text.RegularExpressions.Regex.Escape(LinuxUpgradePrivHelper.FilePath)}"") ([a-z]+(?:-[a-z]+)*)";
        var verbs = System.Text.RegularExpressions.Regex.Matches(script + apt, callPattern).Select(m => m.Groups[1].Value).Distinct().ToList();

        verbs.ShouldContain("flat-begin");
        verbs.ShouldContain("flat-install-release");
        verbs.ShouldContain("snapshot-apt");
        verbs.ShouldContain("scope-run");

        foreach (var verb in verbs)
            helper.ShouldContain($"    {verb}) ", customMessage: $"the helper has no '{verb}' verb but a script calls it");
    }

    [Fact]
    public void ServerNoLongerAsksSudoForAnyGenericEscalation_OnTheHelperLayout()
    {
        // In the helper (non-root) branch of every Phase B flow, none of the legacy generic sudo commands may
        // remain reachable. The legacy forms survive only behind PHASE_B_AS_ROOT=1 / PRIV_MODE=none / the
        // layout probe (hosts that still have the old sudoers) — proven by the executed scenarios above.
        var script = LinuxTentacleUpgradeStrategy.BuildScript(Target);

        script.ShouldNotContain("sudo chown -R \"$SERVICE_USER:$SERVICE_USER\" \"$INSTALL_DIR\"\n  fi\n\n  # ", customMessage: "flat swap must not chown the install tree through sudo on the helper layout");
        script.ShouldContain("[ -O \"$STATUS_FILE\" ] || sudo chown", customMessage: "a file we already own is never chowned through sudo (chown follows symlinks)");
    }

    // ── Harness ─────────────────────────────────────────────────────────────

    private (int ExitCode, string Output) RunPhaseB(string method, bool versioned = false, string extract = "", string oldVerTarget = "", string snapshot = "", bool rootOwnedInstall = false, string tmpdir = null, bool asRoot = false)
    {
        var script = RenderForTest(rootOwnedInstall);
        var path = Path.Combine(_root, "scoped.sh");
        File.WriteAllText(path, script);

        var psi = new ProcessStartInfo("/bin/bash", $"\"{path}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _root };
        psi.Environment["PATH"] = _stubs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["SQUID_UPGRADE_SCOPED"] = "1";
        psi.Environment["SQUID_UPGRADE_STARTED_AT"] = "2026-01-01T00:00:00Z";
        psi.Environment["SQUID_UPGRADE_BASELINE_VERSION"] = Old;
        psi.Environment["SQUID_UPGRADE_BASELINE_HEALTHZ"] = "OK";
        psi.Environment["SQUID_UPGRADE_ROLLBACK_SNAPSHOT"] = snapshot;
        psi.Environment["SQUID_UPGRADE_KEEP_VERSIONS"] = "3";
        psi.Environment["INSTALL_METHOD"] = method;
        psi.Environment["IS_VERSIONED"] = versioned ? "1" : "0";
        psi.Environment["OLD_VER_TARGET"] = oldVerTarget;
        psi.Environment["EXTRACT"] = extract;
        psi.Environment["OLD_VERSION_APT"] = Old;
        psi.Environment["OLD_VERSION_RPM"] = $"{Old}-1";
        psi.Environment["STUB_DEB_VERSION"] = Old;
        if (tmpdir != null) psi.Environment["TMPDIR"] = tmpdir;
        if (asRoot) psi.Environment["STUB_AS_ROOT"] = "1";

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(TimeSpan.FromSeconds(90)))
        {
            p.Kill(true);
            Assert.Fail("Phase B did not finish within 90s (a sudo prompt or an unstubbed wait?)\n" + stdout.Result + stderr.Result);
        }

        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private PrivHelperSandbox.Paths SandboxPaths() => new(_stubs, _snap, _log, _bin, _dropins, _tmp, _opt, Path.Combine(_root, "work"), Path.Combine(_root, "etc"), Path.Combine(_root, "environment"), _conf);

    /// <param name="rootOwnedInstall">The test user cannot create a root-owned dir, so the script's "is the install dir ours?" test
    /// is forced to false to take the root-owned branch; the helper side is unchanged production text.</param>
    private string RenderForTest(bool rootOwnedInstall = false)
    {
        var script = LinuxTentacleUpgradeStrategy.BuildScript(Target);

        if (rootOwnedInstall) script = Once(script, "if [ -O \"$INSTALL_DIR\" ]; then\n    run_priv flat-begin", "if false; then\n    run_priv flat-begin");

        script = Once(script, "INSTALL_DIR=\"/opt/squid-tentacle\"", $"INSTALL_DIR=\"{_installDir}\"");
        script = Once(script, "STATUS_DIR=\"/var/lib/squid-tentacle\"", $"STATUS_DIR=\"{_state}\"");
        script = Once(script, "LOG_FILE=\"/var/log/squid-tentacle-upgrade.log\"", $"LOG_FILE=\"{_log}\"");
        script = Once(script, $"UPGRADE_PRIV_HELPER=\"{LinuxUpgradePrivHelper.FilePath}\"", $"UPGRADE_PRIV_HELPER=\"{_helper}\"");
        script = Once(script, "HEALTHCHECK_RETRIES=90\n", "HEALTHCHECK_RETRIES=2\n");
        script = Once(script, $"PACKAGE_INSTALL_HELPER=\"{LinuxPackageInstallHelper.FilePath}\"", $"PACKAGE_INSTALL_HELPER=\"{_pkgHelper}\"");
        script = Once(script, "local sudoers_file=\"/etc/sudoers.d/squid-tentacle-upgrade\"", $"local sudoers_file=\"{_sudoersFile}\"");
        script = Once(script, "local conf_dir=\"/etc/squid-tentacle-upgrade\"", $"local conf_dir=\"{_conf}\"");
        if (_mirror != null) script = Once(script, "\nDOWNLOAD_BASE_URL_OVERRIDE=\"\"\n", $"\nDOWNLOAD_BASE_URL_OVERRIDE=\"{_mirror}\"\n");
        script = Once(script, "[ -d /etc/sudoers.d ] && command -v visudo", _sudoersPrerequisites ?? $"[ -d {_root} ] && command -v visudo");

        // The script's OWN probe is replaced; the second occurrence is inside the embedded helper text refresh writes, which must stay byte-exact.
        const string probe = "have_setpriv() { command -v setpriv >/dev/null 2>&1; }";
        var own = script.IndexOf(probe, StringComparison.Ordinal);

        own.ShouldBeGreaterThan(-1);
        script = script[..own] + (_hostHasSetpriv ? "have_setpriv() { return 0; }" : "have_setpriv() { return 1; }") + script[(own + probe.Length)..];

        return script;
    }

    private static string Once(string text, string old, string replacement)
    {
        (text.Split(old).Length - 1).ShouldBe(1, $"expected exactly one '{old}' in the rendered script");

        return text.Replace(old, replacement, StringComparison.Ordinal);
    }

    private void WriteStubs()
    {
        // sudo: enforce the sudoers file ON DISK with sudo's own matching rules - a bare-path rule matches any
        // arguments, "cmd *" matches any suffix, anything else must match the argv exactly; no match = "password
        // required". Inside a stand-in root scope (STUB_AS_ROOT) sudo is a pass-through, as it is for real root.
        Stub("sudo", $$"""
            [ "${1:-}" = "-n" ] && shift
            if [ "${1:-}" = "-l" ]; then
              # sudo -n -l CMD: exit 0 when the sudoers file grants CMD (any arguments for a bare-path rule), 1 otherwise; a probe is never a denial.
              shift
              [ -n "${STUB_AS_ROOT:-}" ] && exit 0
              probed=$(command -v "$1" 2>/dev/null || echo "$1")
              [ -e "$probed" ] || exit 1
              while IFS= read -r line; do
                case "$line" in *"NOPASSWD: "*) ;; *) continue ;; esac
                [ "${line#*NOPASSWD: }" = "$probed" ] && exit 0
              done < "{{_sudoersFile}}"
              exit 1
            fi
            first="$1"
            resolved=$(command -v "$1" 2>/dev/null || echo "$1")
            shift
            if [ -n "${STUB_AS_ROOT:-}" ]; then
              [ "$first" = ":" ] && exit 0
              exec "$resolved" "$@"
            fi
            cmd="$resolved"
            for a in "$@"; do cmd="$cmd $a"; done
            while IFS= read -r line; do
              case "$line" in *"NOPASSWD: "*) ;; *) continue ;; esac
              rule="${line#*NOPASSWD: }"
              if [ "$rule" = "$resolved" ]; then
                exec env SUDO_UID="$(id -u)" SUDO_GID="$(id -g)" "$resolved" "$@"
              fi
              case "$rule" in
                *" *") case "$cmd" in "${rule% \*}"*) exec "$resolved" "$@" ;; esac ;;
                *) [ "$rule" = "$cmd" ] && exec "$resolved" "$@" ;;
              esac
            done < "{{_sudoersFile}}"
            echo "$cmd" >> "{{_denied}}"
            echo "sudo: a password is required" >&2
            exit 1
            """);

        // A stand-in root scope: `id -u` reports 0 there. getent/chown/install are neutralised because the test user is not root.
        Stub("id", "[ \"$1\" = \"-u\" ] && [ -n \"${STUB_AS_ROOT:-}\" ] && { echo 0; exit 0; }; exec /usr/bin/id \"$@\"");
        Stub("getent", "exit 0");
        Stub("visudo", $$"""
            [ -e "{{_root}}/visudo-fails" ] && exit 1
            for real in /usr/sbin/visudo /usr/bin/visudo /sbin/visudo /opt/homebrew/sbin/visudo; do [ -x "$real" ] && exec "$real" "$@"; done
            exit 0
            """);
        // chown is recorded (not performed: the test user is not root) together with the status the file holds at that moment,
        // so a test can prove the LAST status written was followed by a chown to the service user.
        Stub("chown", $$"""
            echo "chown $* status=$(grep -o '"status": "[A-Z_]*"' "{{_statusFile}}" 2>/dev/null | head -1)" >> "{{_root}}/chown.log"
            exit 0
            """);
        Stub("install", """
            args=(); skip=0
            for a in "$@"; do
              if [ "$skip" = 1 ]; then skip=0; continue; fi
              case "$a" in -o|-g) skip=1 ;; *) args+=("$a") ;; esac
            done
            exec /usr/bin/install "${args[@]}"
            """);

        // su -s /bin/sh USER -c CMD: run CMD as the (non-root) service user, i.e. NOT in the root scope.
        Stub("su", $$"""
            [ -e "{{_root}}/su-fails" ] && exit 1
            unset STUB_AS_ROOT
            exec /bin/sh -c "$5"
            """);

        // The helper resolves setpriv on the sandbox PATH (the stand-in scope below drops privileges itself, by --reuid).
        Stub("setpriv", "exec \"$@\"");

        // systemd-run --scope ... [setpriv --reuid=U --regid=G --clear-groups] [--setenv=K=V]... bash SCRIPT: a stand-in scope. Root unless a setpriv drop is requested.
        Stub("systemd-run", $$"""
            echo "systemd-run $*" >> "{{_calls}}"
            envs=(); as_root=1; script=""
            for a in "$@"; do
              case "$a" in
                --setenv=*) envs+=("${a#--setenv=}") ;;
                --reuid=*) as_root="" ;;
                --*) ;;
                *) script="$a" ;;
              esac
            done
            if [ -n "$as_root" ]; then envs+=("STUB_AS_ROOT=1"); fi
            exec env -i PATH="$PATH" TMPDIR="${TMPDIR:-/tmp}" "${envs[@]}" /bin/bash "$script"
            """);

        Stub("systemctl", $$"""
            case "$1" in
              --version) echo "systemd 250" ;;
              is-active) exit 0 ;;
              show) case "$3" in
                      TimeoutStopUSec) echo "TimeoutStopUSec=30s" ;;
                      ActiveState) echo "ActiveState=inactive" ;;
                      MainPID) echo 4242 ;;
                      NRestarts) echo 0 ;;
                    esac ;;
              *) echo "systemctl $*" >> "{{_calls}}" ;;
            esac
            """);
        Stub("timeout", "shift; exec \"$@\"");
        Stub("sleep", "exit 0");
        Stub("dpkg", $"echo \"dpkg $*\" >> \"{_calls}\"; echo rolled > \"{_root}/rolledback\"");
        Stub("dnf", $"echo \"dnf $*\" >> \"{_calls}\"; echo rolled > \"{_root}/rolledback\"");
        Stub("yum", $"echo \"yum $*\" >> \"{_calls}\"");
        Stub("apt-get", $"echo \"apt-get $*\" >> \"{_calls}\"");
        Stub("dpkg-query", "exit 1");
        Stub("dpkg-deb", "case \"$3\" in Package) echo squid-tentacle ;; Version) echo \"${STUB_DEB_VERSION:-0}\" ;; esac");
        Stub("sha256sum", "exec shasum -a 256 \"$@\"", onlyIfMissing: "/usr/bin/sha256sum");

        // GNU `mv -T` is not available on macOS: emulate it (a symlink destination is replaced, not entered).
        Stub("mv", """
            args=(); t=0
            for a in "$@"; do if [ "$a" = "-T" ]; then t=1; else args+=("$a"); fi; done
            if [ "$t" = 1 ] && [ -L "${args[1]}" ]; then rm -f "${args[1]}"; fi
            exec /bin/mv "${args[@]}"
            """);

        // curl: the healthz probe. Mode decided per scenario by SetHealth().
        // Also stands in for the release host: the root helper's tarball + .sha256 downloads are served from files.
        Stub("curl", $$"""
            url=""; out=""; prev=""
            for a in "$@"; do
              case "$prev" in -o) out="$a" ;; esac
              case "$a" in http*) url="$a" ;; esac
              prev="$a"
            done
            case "$url" in
              *squid-tentacle-*.sha256) echo "$url proxy=${https_proxy:-}" >> "{{_root}}/curl.log"; [ -f "{{_root}}/served.sha256" ] && cat "{{_root}}/served.sha256" || exit 22; exit 0 ;;
              *squid-tentacle-*.tar.gz) echo "$url proxy=${https_proxy:-}" >> "{{_root}}/curl.log"; [ -f "{{_root}}/served.tgz" ] && cp "{{_root}}/served.tgz" "$out" || exit 22; exit 0 ;;
            esac
            mode=$(cat "{{_root}}/health-mode")
            case "$mode" in
              ok) exit 0 ;;
              after-rollback) [ -e "{{_root}}/rolledback" ] ;;
              flat-old-only) grep -q "{{Old}}" "{{_installDir}}/Squid.Tentacle" ;;
              never) exit 1 ;;
            esac
            """);
    }

    private void Stub(string name, string body, string onlyIfMissing = null)
    {
        if (onlyIfMissing != null && File.Exists(onlyIfMissing)) return;

        var path = Path.Combine(_stubs, name);
        File.WriteAllText(path, $"#!/bin/bash\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string InstalledSudoers() => PrivilegeLayoutFiles.RenderSudoers(PrivilegeLayoutFiles.SudoersResource, "squid-tentacle", _state)
        .Replace(LinuxUpgradePrivHelper.FilePath, _helper, StringComparison.Ordinal);

    /// <summary>The pre-fix grant (abridged to the rules the upgrade used), for this sandbox's tool paths and state dir.</summary>
    private string LegacySudoers() =>
        $"squid-tentacle ALL=(root) NOPASSWD: {Path.Combine(_stubs, "systemd-run")} --scope --collect --quiet *\n" +
        $"squid-tentacle ALL=(root) NOPASSWD: {_pkgHelper}\n" +
        "squid-tentacle ALL=(root) NOPASSWD: /bin/mkdir -p " + _state + "\n" +
        "squid-tentacle ALL=(root) NOPASSWD: /usr/bin/mkdir -p " + _state + "\n" +
        "squid-tentacle ALL=(root) NOPASSWD: /usr/bin/dpkg -i --force-downgrade /var/lib/squid-tentacle/rollback/squid-tentacle_*.deb\n";

    private static string Run(string file, string arg)
    {
        var psi = new ProcessStartInfo(file, arg) { RedirectStandardOutput = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();

        return output;
    }

    /// <summary>
    /// Runs the real Phase A scope-detach segment of the rendered script (its `exec` hands over to the stand-in
    /// scope, which runs the real Phase B from the scoped copy Phase A wrote). Starts after the bash-4-only flock preamble (the segment itself is bash 3.2 compatible).
    /// </summary>
    private (int ExitCode, string Output) RunPhaseA()
    {
        // Phase A wrote IN_PROGRESS ("Selecting upgrade method") before the hand-off; the harness stubs write_status, so put it there.
        File.WriteAllText(_statusFile, "{\n  \"status\": \"IN_PROGRESS\"\n}\n");

        var script = RenderForTest();
        var start = script.IndexOf("  SCOPED_SCRIPT=\"/tmp/squid-upgrade-scoped-", StringComparison.Ordinal);
        var end = script.IndexOf("# ══════════════════════════════════════════════════════════════════════════════\n# PHASE B", StringComparison.Ordinal);

        start.ShouldBeGreaterThan(0);
        end.ShouldBeGreaterThan(start);

        var segment = Once(script.Substring(start, end - start), "/tmp/squid-upgrade-scoped-", Path.Combine(_tmp, "squid-upgrade-scoped-"));
        var scriptPath = Path.Combine(_root, "full-script.sh");
        File.WriteAllText(scriptPath, script);

        var harness = $$"""
            set -euo pipefail
            TARGET_VERSION={{Target}}; STARTED_AT=2026-01-01T00:00:00Z; BASELINE_VERSION={{Old}}; BASELINE_HEALTHZ=OK
            INSTALL_DIR="{{_installDir}}"; SERVICE_NAME=squid-tentacle; SERVICE_USER=squid-tentacle
            HEALTHCHECK_URL=http://127.0.0.1:1/healthz; STAGE=$(mktemp -d); EXTRACT=""
            STATUS_DIR="{{_state}}"; STATUS_FILE="{{_statusFile}}"; LOCK_FILE="{{_state}}/upgrade.lock"
            INSTALL_METHOD=apt; OLD_VERSION_APT={{Old}}; OLD_VERSION_RPM=""; IS_VERSIONED=0; OLD_VER_TARGET=""
            UPGRADE_PRIV_HELPER="{{_helper}}"; PACKAGE_INSTALL_HELPER="{{_pkgHelper}}"
            SQUID_UPGRADE_ROLLBACK_SNAPSHOT=""
            write_status() { echo "$*" >> "{{_root}}/status-calls.log"; }
            emit_event() { :; }
            if true; then
            {{segment}}
            """;

        var psi = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _root };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(harness);
        psi.ArgumentList.Add(scriptPath);
        psi.Environment["PATH"] = _stubs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["STUB_DEB_VERSION"] = Old;

        foreach (var proxy in new[] { "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY", "no_proxy", "NO_PROXY", "all_proxy", "ALL_PROXY" }) psi.Environment.Remove(proxy);
        foreach (var (k, v) in _phaseAEnv) psi.Environment[k] = v;

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(TimeSpan.FromSeconds(120)))
        {
            proc.Kill(true);
            Assert.Fail("Phase A did not finish within 120s\n" + stdout.Result + stderr.Result);
        }

        return (proc.ExitCode, stdout.Result + stderr.Result);
    }

    private void SetHealth(string mode) => File.WriteAllText(Path.Combine(_root, "health-mode"), mode);

    private string Mk(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static void Exe(string path, string version)
    {
        File.WriteAllText(path, $"#!/bin/sh\necho {version}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private void NewFlatInstall(string version)
    {
        Directory.CreateDirectory(_installDir);
        Exe(Path.Combine(_installDir, "Squid.Tentacle"), version);
        File.CreateSymbolicLink(Path.Combine(_installDir, "squid-tentacle"), Path.Combine(_installDir, "Squid.Tentacle"));
    }

    private string NewVersionDir(string version)
    {
        var dir = Path.Combine(_installDir, "versions", version);
        Directory.CreateDirectory(dir);
        Exe(Path.Combine(dir, "Squid.Tentacle"), version);

        return dir;
    }

    private string NewExtract(string version)
    {
        var dir = Path.Combine(_tmp, "squid-tentacle-upgrade-AbC123", "extract");
        Directory.CreateDirectory(dir);
        Exe(Path.Combine(dir, "Squid.Tentacle"), version);

        return dir;
    }

    private string NewSnapshot(string version)
    {
        Directory.CreateDirectory(_snap);
        var deb = Path.Combine(_snap, $"squid-tentacle_{version}_amd64.deb");
        File.WriteAllText(deb, "deb-bytes");
        File.WriteAllText(deb + ".sha256", Sha(deb));

        return deb;
    }

    private static string Sha(string file)
    {
        var psi = new ProcessStartInfo("sha256sum", $"\"{Path.GetFileName(file)}\"") { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file)! };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();

        return output;
    }

    private string Status() => File.Exists(_statusFile) ? File.ReadAllText(_statusFile) : "<no status file>";

    private void NoDenied()
    {
        var denied = File.ReadAllText(_denied).Trim();

        (denied == "").ShouldBeTrue($"the script asked sudo for commands the shipped sudoers file does not grant (a real host would hang on a password prompt or fail):\n{denied}");
    }

    private string Calls() => File.ReadAllText(_calls).Trim();
}
