using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// Runs the REAL <c>upgrade-priv</c> helper text under a real <c>/bin/sh</c> with hostile arguments.
/// Only the production path constants and the "owned by root" test are rewritten (test-time text
/// transform with a drift guard that each rewrite applied exactly once) so the helper can run as an
/// ordinary user against temp dirs; every validation, every branch and every exec'd argv is the
/// production text. System tools (systemctl, systemd-run, apt-get, dpkg, dnf, dpkg-deb) are recording stubs.
///
/// <para>Skipped when the test process is root: the helper refuses root callers by design, and a root
/// test run could not prove the validators.</para>
/// </summary>
public sealed class UpgradePrivHelperTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("squid-priv-").FullName;
    private readonly string _stubs;
    private readonly string _opt;
    private readonly string _tmp;
    private readonly string _snap;
    private readonly string _log;
    private readonly string _bin;
    private readonly string _dropins;
    private readonly string _helper;
    private readonly string _calls;
    private readonly string _uid = Run("id", "-u").Trim();
    private readonly string _gid = Run("id", "-g").Trim();

    public UpgradePrivHelperTests()
    {
        _stubs = Mk("stubs");
        _opt = Mk("opt");
        _tmp = Mk("tmp");
        _snap = Path.Combine(_root, "rollback");
        _log = Path.Combine(_root, "upgrade.log");
        _bin = Mk("bin");
        _dropins = Mk("dropins");
        _calls = Path.Combine(_root, "calls.log");
        File.WriteAllText(_calls, "");

        foreach (var tool in new[] { "systemctl", "systemd-run", "apt-get", "dpkg", "dnf", "yum" }) WriteStub(tool, $"echo \"{tool} $*\" >> '{_calls}'");

        // dpkg-deb -f FILE Field: Package is fixed, Version comes from the stub environment.
        WriteStub("dpkg-deb", "case \"$3\" in Package) echo squid-tentacle ;; Version) echo \"${STUB_DEB_VERSION:-0}\" ;; esac");
        WriteStub("sha256sum", "exec shasum -a 256 \"$@\"", onlyIfMissing: "/usr/bin/sha256sum");

        _helper = Path.Combine(_root, "upgrade-priv");
        File.WriteAllText(_helper, TransformForTest(PrivilegeLayoutFiles.UpgradePrivResource));
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // ── ping + caller identity ──────────────────────────────────────────────

    [Fact]
    public void Ping_Succeeds()
    {
        Helper("ping").Stdout.Trim().ShouldBe("squid-tentacle-upgrade-priv/1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("abc")]
    [InlineData("1000; id")]
    public void CallerVerbs_RefuseARunWithoutARealNonRootSudoCaller(string sudoUid)
    {
        if (IsRoot) return;

        var r = HelperSudo(sudoUid, _gid, "prepare-log");

        r.ExitCode.ShouldBe(66);
        File.Exists(_log).ShouldBeFalse();
    }

    // ── service ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("stop", "squid-tentacle")]
    [InlineData("start", "squid-tentacle")]
    [InlineData("restart", "squid-tentacle")]
    [InlineData("reset-failed", "squid-tentacle")]
    [InlineData("restart", "squid-tentacle.service")]
    [InlineData("restart", "squid-tentacle-prod_1@x")]
    public void Service_AllowsOnlyFixedActionsOnTentacleUnits(string action, string unit)
    {
        Helper("service", action, unit).ExitCode.ShouldBe(0);
        Calls().ShouldBe($"systemctl {action} {unit}");
    }

    [Theory]
    [InlineData("restart", "sshd")]
    [InlineData("restart", "squid-tentacle;id")]
    [InlineData("restart", "squid-tentacle sshd")]
    [InlineData("restart", "squid-tentacle\nsshd")]
    [InlineData("restart", "squid-tentacle.mount")]
    [InlineData("restart", "squid-tentacle.service.d")]
    [InlineData("restart", "squid-tentaclefoo")]
    [InlineData("restart", "../squid-tentacle")]
    [InlineData("restart", "--now")]
    [InlineData("restart", "")]
    [InlineData("disable", "squid-tentacle")]
    [InlineData("kill", "squid-tentacle")]
    [InlineData("edit", "squid-tentacle")]
    [InlineData("enable", "squid-tentacle")]
    [InlineData("restart", "squid-tentacle-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Service_RejectsHostileActionsAndUnitNames_WithoutRunningSystemctl(string action, string unit)
    {
        Helper("service", action, unit).ExitCode.ShouldBeOneOf(64, 65);
        Calls().ShouldBe("");
    }

    [Fact]
    public void Service_RejectsExtraArguments_AndDaemonReloadTakesNone()
    {
        Helper("service", "restart", "squid-tentacle", "extra").ExitCode.ShouldBe(64);
        Helper("service", "daemon-reload", "squid-tentacle").ExitCode.ShouldBe(64);
        Calls().ShouldBe("");

        Helper("service", "daemon-reload").ExitCode.ShouldBe(0);
        Calls().ShouldBe("systemctl daemon-reload");
    }

    [Fact]
    public void UnknownVerbAndNoVerb_AreUsageErrors()
    {
        Helper("bash", "-c", "id").ExitCode.ShouldBe(64);
        Helper("exec", "/bin/sh").ExitCode.ShouldBe(64);
        Helper().ExitCode.ShouldBe(64);
        Calls().ShouldBe("");
    }

    // ── scope-run: the old `sudo systemd-run *` escalation, now a no-escalation detach ──────────────────

    [Fact]
    public void ScopeRun_RunsTheCallersOwnScript_AsTheCaller_NeverAsRoot()
    {
        if (IsRoot) return;

        var script = NewScopedScript();

        Helper("scope-run", "squid-upgrade-1.9.9-4242", script).ExitCode.ShouldBe(0);

        Calls().ShouldBe($"systemd-run --scope --collect --quiet --unit=squid-upgrade-1.9.9-4242 --uid={_uid} --gid={_gid} /bin/bash {script}");
    }

    [Fact]
    public void ScopeRun_UidComesFromSudo_NotFromTheCallersArguments()
    {
        if (IsRoot) return;

        var script = NewScopedScript();

        HelperSudo("1234", "5678", "scope-run", "squid-upgrade-1.9.9-4242", script).ExitCode.ShouldBe(66, "a script not owned by SUDO_UID must be refused");
        Calls().ShouldBe("");
    }

    [Theory]
    [InlineData("sshd", "ok")]
    [InlineData("squid-upgrade-1 --property=ExecStartPre=/bin/id", "ok")]
    [InlineData("squid-upgrade-1;id", "ok")]
    [InlineData("squid-upgrade-", "ok")]
    [InlineData("squid-upgrade-1", "/bin/sh")]
    [InlineData("squid-upgrade-1", "/etc/passwd")]
    [InlineData("squid-upgrade-1", "TMP/squid-upgrade-scoped-1-2.sh;id")]
    [InlineData("squid-upgrade-1", "TMP/squid-upgrade-scoped-1-2.sh extra")]
    [InlineData("squid-upgrade-1", "TMP/../etc/squid-upgrade-scoped-1-2.sh")]
    [InlineData("squid-upgrade-1", "TMP/squid-upgrade-scoped-../../x.sh")]
    [InlineData("squid-upgrade-1", "TMP/sub/squid-upgrade-scoped-1-2.sh")]
    [InlineData("squid-upgrade-1", "TMP/evil.sh")]
    public void ScopeRun_RejectsHostileUnitNamesAndScriptPaths(string unit, string scriptArg)
    {
        if (IsRoot) return;

        var script = scriptArg == "ok" ? NewScopedScript() : scriptArg.Replace("TMP", _tmp, StringComparison.Ordinal);

        Helper("scope-run", unit, script).ExitCode.ShouldBeOneOf(65, 66);
        Calls().ShouldBe("");
    }

    [Fact]
    public void ScopeRun_RefusesASymlinkedScript_AndExtraArguments()
    {
        if (IsRoot) return;

        var real = NewScopedScript();
        var link = Path.Combine(_tmp, "squid-upgrade-scoped-9-9.sh");
        File.CreateSymbolicLink(link, real);

        Helper("scope-run", "squid-upgrade-1", link).ExitCode.ShouldBe(66);
        Helper("scope-run", "squid-upgrade-1", real, "--uid=0").ExitCode.ShouldBe(64);
        Calls().ShouldBe("");
    }

    // ── flat install swap (/opt is root-owned, so this is the only part that needs root) ───────────────

    [Fact]
    public void FlatSwap_MovesTheInstallAsideAndTheExtractIntoPlace_ThenRestoreAndDiscardWork()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        var extract = NewExtract("new");

        Helper("flat-swap", dir, extract).ExitCode.ShouldBe(0);
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("new");
        File.ReadAllText(Path.Combine(dir + ".bak", "Squid.Tentacle")).ShouldBe("old");

        Helper("flat-restore", dir).ExitCode.ShouldBe(0);
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("old");
        Directory.Exists(dir + ".bak").ShouldBeFalse();

        Directory.CreateDirectory(dir + ".bak");
        File.WriteAllText(Path.Combine(dir + ".bak", "Squid.Tentacle"), "x");
        Helper("flat-discard", dir).ExitCode.ShouldBe(0);
        Directory.Exists(dir + ".bak").ShouldBeFalse();
    }

    [Theory]
    [InlineData("OPT/../etc")]
    [InlineData("OPT/a/b")]
    [InlineData("OPT/.hidden")]
    [InlineData("OPT/..")]
    [InlineData("OPT/with space")]
    [InlineData("OPT/semi;colon")]
    [InlineData("OPT/dollar$x")]
    [InlineData("OPT/")]
    [InlineData("OPT")]
    [InlineData("relative/path")]
    [InlineData("/etc")]
    [InlineData("/usr/lib/systemd")]
    public void FlatSwap_RejectsDirectoriesOutsideOneOptComponent(string dirArg)
    {
        if (IsRoot) return;

        var extract = NewExtract("new");
        var dir = dirArg.Replace("OPT", _opt, StringComparison.Ordinal);

        Helper("flat-swap", dir, extract).ExitCode.ShouldBeOneOf(65, 66);
        Helper("flat-restore", dir).ExitCode.ShouldBeOneOf(65, 66);
        Helper("flat-discard", dir).ExitCode.ShouldBeOneOf(65, 66);
        Directory.Exists(extract).ShouldBeTrue("a rejected swap must not move the extract");
    }

    [Fact]
    public void FlatSwap_RefusesADirThatIsNotATentacleInstall_ASymlink_OrAForeignExtract()
    {
        if (IsRoot) return;

        var other = Path.Combine(_opt, "other-app");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "data"), "precious");

        var extract = NewExtract("new");

        Helper("flat-swap", other, extract).ExitCode.ShouldBe(66, "no Squid.Tentacle marker: not ours to replace");
        File.ReadAllText(Path.Combine(other, "data")).ShouldBe("precious");

        var real = NewInstall("real-install", "x");
        var link = Path.Combine(_opt, "link-install");
        Directory.CreateSymbolicLink(link, real);
        Helper("flat-swap", link, extract).ExitCode.ShouldBe(66, "a symlinked install dir would redirect root's mv");

        Helper("flat-swap", real, "/etc").ExitCode.ShouldBe(65);
        Helper("flat-swap", real, _tmp + "/squid-tentacle-upgrade-abc/extract/../../..").ExitCode.ShouldBe(65);
        Helper("flat-swap", real, _tmp + "/squid-tentacle-upgrade-abc/other").ExitCode.ShouldBe(65);
        Helper("flat-swap", real, _tmp + "/not-upgrade/extract").ExitCode.ShouldBe(65);
        File.ReadAllText(Path.Combine(real, "Squid.Tentacle")).ShouldBe("x");
    }

    [Fact]
    public void FlatSwap_DoesNotDeleteAStaleBackupThatIsNotATentacleTree()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        Directory.CreateDirectory(dir + ".bak");
        File.WriteAllText(Path.Combine(dir + ".bak", "precious"), "keep");
        var extract = NewExtract("new");

        Helper("flat-swap", dir, extract).ExitCode.ShouldBe(66);

        File.ReadAllText(Path.Combine(dir + ".bak", "precious")).ShouldBe("keep");
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("old");
    }

    [Fact]
    public void LinkBin_RefusesToOverwriteARegularFile_AndLinksOtherwise()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "x");
        File.WriteAllText(Path.Combine(dir, "squid-tentacle"), "x");
        var link = Path.Combine(_bin, "squid-tentacle");

        File.WriteAllText(link, "somebody else's binary");
        Helper("link-bin", dir).ExitCode.ShouldBe(66);
        File.ReadAllText(link).ShouldBe("somebody else's binary");

        File.Delete(link);
        Helper("link-bin", dir).ExitCode.ShouldBe(0);
        new FileInfo(link).LinkTarget.ShouldBe(Path.Combine(dir, "squid-tentacle"));
    }

    // ── prepare-log ─────────────────────────────────────────────────────────

    [Fact]
    public void PrepareLog_ReplacesASymlinkInsteadOfFollowingIt()
    {
        if (IsRoot) return;

        var victim = Path.Combine(_root, "victim");
        File.WriteAllText(victim, "do not truncate");
        File.CreateSymbolicLink(_log, victim);

        Helper("prepare-log").ExitCode.ShouldBe(0);

        File.ReadAllText(victim).ShouldBe("do not truncate");
        new FileInfo(_log).LinkTarget.ShouldBeNull();
        new FileInfo(_log).Length.ShouldBe(0);
    }

    // ── graceful drop-in: byte-identical to what the pre-fix script wrote ───────────────────────────────

    [Fact]
    public void GracefulDropin_WritesTheExactLegacyContent_AndIsIdempotent()
    {
        Helper("graceful-dropin", "squid-tentacle").ExitCode.ShouldBe(0);

        var file = Path.Combine(_dropins, "squid-tentacle.service.d", "squid-graceful-stop.conf");
        File.ReadAllText(file).ShouldBe("[Unit]\nWants=network-online.target\nAfter=network-online.target\n\n[Service]\nKillMode=mixed\n");
        Calls().ShouldBe("systemctl daemon-reload");

        File.WriteAllText(_calls, "");
        Helper("graceful-dropin", "squid-tentacle").ExitCode.ShouldBe(0);
        Calls().ShouldBe("", "an up-to-date drop-in must not trigger another daemon-reload");

        Helper("graceful-dropin", "sshd").ExitCode.ShouldBe(65);
        Helper("graceful-dropin", "../../etc/cron.d/x").ExitCode.ShouldBe(65);
    }

    // ── snapshots: the old `dpkg -i /var/lib/squid-tentacle/rollback/*.deb` root shell ──────────────────

    [Theory]
    [InlineData("")]
    [InlineData("1.0.0 evil")]
    [InlineData("1.0.0;id")]
    [InlineData("1.0.0\n2.0.0")]
    [InlineData("../../tmp/evil")]
    [InlineData("/tmp/evil.deb")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0=2")]
    [InlineData("1.0.0:1")]
    [InlineData("-1.0.0")]
    [InlineData("1.0.0*")]
    [InlineData("1.0.0-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void VersionedVerbs_RejectHostileVersions_WithoutRunningAnythingPrivileged(string version)
    {
        Helper("snapshot-apt", version).ExitCode.ShouldBeOneOf(64, 65);
        Helper("rollback-apt", version).ExitCode.ShouldBeOneOf(64, 65);
        Helper("rollback-pkg", "dnf", version).ExitCode.ShouldBeOneOf(64, 65);
        Helper("rollback-pkg", "yum", version).ExitCode.ShouldBeOneOf(64, 65);
        Calls().ShouldBe("");
        Directory.Exists(_snap).ShouldBeFalse();
    }

    [Fact]
    public void RollbackPkg_OnlyDnfOrYum_WithAFixedArgv()
    {
        Helper("rollback-pkg", "rpm", "1.0.0-1").ExitCode.ShouldBe(64);
        Helper("rollback-pkg", "dnf", "1.0.0-1", "extra").ExitCode.ShouldBe(64);
        Calls().ShouldBe("");

        Helper("rollback-pkg", "dnf", "1.0.0-1").ExitCode.ShouldBe(0);
        Calls().ShouldBe("dnf downgrade -y squid-tentacle-1.0.0-1");
    }

    [Fact]
    public void RollbackApt_AppliesOnlyAVerifiedRootOwnedSnapshot_ViaAFixedDpkgArgv()
    {
        Directory.CreateDirectory(_snap);
        var deb = Path.Combine(_snap, "squid-tentacle_1.0.0_amd64.deb");
        File.WriteAllText(deb, "deb-bytes");
        WriteSha(deb);

        HelperEnv(new() { ["STUB_DEB_VERSION"] = "1.0.0" }, "rollback-apt", "1.0.0").ExitCode.ShouldBe(0);

        Calls().ShouldBe($"dpkg -i --force-downgrade {deb}");
    }

    [Fact]
    public void RollbackApt_RefusesATamperedSnapshot_AMissingOne_AWrongVersion_AndASymlinkedDir()
    {
        Directory.CreateDirectory(_snap);
        var deb = Path.Combine(_snap, "squid-tentacle_1.0.0_amd64.deb");
        File.WriteAllText(deb, "deb-bytes");
        WriteSha(deb);
        var env = new Dictionary<string, string> { ["STUB_DEB_VERSION"] = "1.0.0" };

        HelperEnv(env, "rollback-apt", "2.0.0").ExitCode.ShouldBe(66);

        File.WriteAllText(deb, "TAMPERED");
        HelperEnv(env, "rollback-apt", "1.0.0").ExitCode.ShouldBe(66);

        File.WriteAllText(deb, "deb-bytes");
        HelperEnv(new() { ["STUB_DEB_VERSION"] = "9.9.9" }, "rollback-apt", "1.0.0").ExitCode.ShouldBe(66);

        File.WriteAllText(Path.Combine(_snap, "squid-tentacle_1.0.0_arm64.deb"), "second");
        HelperEnv(env, "rollback-apt", "1.0.0").ExitCode.ShouldBe(66, "two candidates for one version is ambiguous");
        File.Delete(Path.Combine(_snap, "squid-tentacle_1.0.0_arm64.deb"));

        var elsewhere = Path.Combine(_root, "attacker-dir");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "squid-tentacle_1.0.0_amd64.deb"), "deb-bytes");
        WriteSha(Path.Combine(elsewhere, "squid-tentacle_1.0.0_amd64.deb")); // fully valid content: only the symlink itself may stop it
        Directory.Delete(_snap, true);
        Directory.CreateSymbolicLink(_snap, elsewhere);
        HelperEnv(env, "rollback-apt", "1.0.0").ExitCode.ShouldBe(66, "a symlinked rollback dir must never be trusted");

        Calls().ShouldBe("", "dpkg must not run for any refused snapshot");
    }

    [Fact]
    public void SnapshotApt_DownloadsFromTheRepoOnly_RecordsAChecksum_AndReplacesOlderSnapshots()
    {
        Directory.CreateDirectory(_snap);
        File.WriteAllText(Path.Combine(_snap, "squid-tentacle_0.9.0_amd64.deb"), "old");
        // apt-get download drops the .deb into the CWD (the snapshot dir).
        WriteStub("apt-get", $"echo \"apt-get $*\" >> '{_calls}'; if [ \"$1\" = download ]; then echo bytes > squid-tentacle_1.0.0_amd64.deb; fi");

        var r = HelperEnv(new() { ["STUB_DEB_VERSION"] = "1.0.0" }, "snapshot-apt", "1.0.0");

        r.ExitCode.ShouldBe(0, r.Stderr);
        r.Stdout.Trim().ShouldBe($"snapshot={Path.Combine(_snap, "squid-tentacle_1.0.0_amd64.deb")}");
        File.Exists(Path.Combine(_snap, "squid-tentacle_0.9.0_amd64.deb")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(_snap, "squid-tentacle_1.0.0_amd64.deb.sha256")).ShouldContain("squid-tentacle_1.0.0_amd64.deb");

        var calls = Calls().Split('\n');
        calls.Length.ShouldBe(2);
        calls[0].ShouldBe("apt-get update -qq -o Dir::Etc::sourcelist=sources.list.d/squid.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0 -o Acquire::http::Timeout=60 -o Acquire::Retries=1");
        calls[1].ShouldBe("apt-get download -o Acquire::http::Timeout=120 -o Acquire::Retries=1 squid-tentacle=1.0.0");
    }

    [Fact]
    public void SnapshotApt_DiscardsAPackageThatIsNotTheRequestedVersion_AndRefusesASymlinkedDir()
    {
        WriteStub("apt-get", "if [ \"$1\" = download ]; then echo bytes > squid-tentacle_1.0.0_amd64.deb; fi");

        HelperEnv(new() { ["STUB_DEB_VERSION"] = "6.6.6" }, "snapshot-apt", "1.0.0").ExitCode.ShouldBe(1);
        Directory.GetFiles(_snap).ShouldBeEmpty("a mismatching download must be deleted, not kept as a snapshot");

        Directory.Delete(_snap, true);
        Directory.CreateSymbolicLink(_snap, Mk("attacker"));
        Helper("snapshot-apt", "1.0.0").ExitCode.ShouldBe(66);
    }

    // ── helper-text invariants ──────────────────────────────────────────────

    [Fact]
    public void HelperText_DoesNotUseAnyShellEvaluationOfCallerInput()
    {
        var text = PrivilegeLayoutFiles.UpgradePrivResource;

        foreach (var forbidden in new[] { "eval ", "sh -c", "bash -c", "$(cat \"$2\")", "source ", ". \"$" })
            text.ShouldNotContain(forbidden);

        text.ShouldContain("env -i PATH=\"$SAFE_PATH\"");
        text.ShouldContain("LC_ALL=C");
    }

    [Fact]
    public void ProductionConstants_AreTheOnesTheTestRewrote_OnceEach()
    {
        // The transform in TransformForTest asserts the same; this pins the production values themselves.
        var text = PrivilegeLayoutFiles.UpgradePrivResource;

        text.ShouldContain("SNAPSHOT_DIR=/var/lib/squid-tentacle-rollback\n");
        text.ShouldContain("LOG_FILE=/var/log/squid-tentacle-upgrade.log\n");
        text.ShouldContain("BIN_LINK=/usr/local/bin/squid-tentacle\n");
        text.ShouldContain("DROPIN_ROOT=/etc/systemd/system\n");
        text.ShouldContain("TMP_ROOT=/tmp\n");
        text.ShouldContain("OPT_ROOT=/opt\n");
        text.ShouldContain("SAFE_PATH=/usr/sbin:/usr/bin:/sbin:/bin\n");
    }

    // ── harness ─────────────────────────────────────────────────────────────

    private static bool IsRoot => Environment.UserName == "root";

    private string Mk(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private string TransformForTest(string text) => PrivHelperSandbox.Transform(text, new PrivHelperSandbox.Paths(_stubs, _snap, _log, _bin, _dropins, _tmp, _opt));

    private string NewScopedScript()
    {
        var path = Path.Combine(_tmp, $"squid-upgrade-scoped-{Environment.TickCount64}-17000000{Directory.GetFiles(_tmp).Length}.sh");
        File.WriteAllText(path, "#!/bin/bash\n");

        return path;
    }

    private string NewInstall(string name, string marker)
    {
        var dir = Path.Combine(_opt, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Squid.Tentacle"), marker);

        return dir;
    }

    private string NewExtract(string marker)
    {
        var dir = Path.Combine(_tmp, "squid-tentacle-upgrade-AbC123", "extract");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Squid.Tentacle"), marker);

        return dir;
    }

    private void WriteSha(string deb) => File.WriteAllText(deb + ".sha256", Run("sha256sum", Path.GetFileName(deb), dir: Path.GetDirectoryName(deb)));

    private void WriteStub(string name, string body, string onlyIfMissing = null)
    {
        if (onlyIfMissing != null && File.Exists(onlyIfMissing)) return;

        var path = Path.Combine(_stubs, name);
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string Calls() => File.ReadAllText(_calls).TrimEnd('\n');

    private (int ExitCode, string Stdout, string Stderr) Helper(params string[] args) => Invoke(_uid, _gid, null, args);

    private (int ExitCode, string Stdout, string Stderr) HelperEnv(Dictionary<string, string> env, params string[] args) => Invoke(_uid, _gid, env, args);

    private (int ExitCode, string Stdout, string Stderr) HelperSudo(string sudoUid, string sudoGid, params string[] args) => Invoke(sudoUid, sudoGid, null, args);

    private (int ExitCode, string Stdout, string Stderr) Invoke(string sudoUid, string sudoGid, Dictionary<string, string> env, string[] args)
    {
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(_helper);

        foreach (var a in args) psi.ArgumentList.Add(a);

        // A UTF-8 caller locale: only the helper's own LC_ALL=C stops bracket ranges matching non-ASCII.
        psi.Environment["LC_ALL"] = "en_US.UTF-8";
        psi.Environment.Remove("SUDO_UID");
        psi.Environment.Remove("SUDO_GID");

        if (sudoUid != null) psi.Environment["SUDO_UID"] = sudoUid;
        if (sudoGid != null) psi.Environment["SUDO_GID"] = sudoGid;
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;

        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEndAsync();
        p.WaitForExit(TimeSpan.FromSeconds(20)).ShouldBeTrue("helper must finish");

        return (p.ExitCode, stdout.Result, stderr.Result);
    }

    private static string Run(string file, string arg, string dir = null)
    {
        var psi = new ProcessStartInfo(file, arg) { RedirectStandardOutput = true, UseShellExecute = false };
        if (dir != null) psi.WorkingDirectory = dir;
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();

        return output;
    }
}
