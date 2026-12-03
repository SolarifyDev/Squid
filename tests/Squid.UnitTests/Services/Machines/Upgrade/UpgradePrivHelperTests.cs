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
    private string _conf => Path.Combine(_root, "conf");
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

        foreach (var tool in new[] { "systemctl", "apt-get", "dpkg", "dnf", "yum" }) WriteStub(tool, $"echo \"{tool} $*\" >> '{_calls}'");

        // systemd-run stand-in with the real scope grammar: unknown options fail, --uid/--gid/--unit are consumed, the command runs.
        WriteStub("systemd-run", $$"""
            echo "systemd-run $*" >> '{{_calls}}'
            while [ "$#" -gt 0 ]; do
              case "$1" in
                --scope|--collect|--quiet|--unit=*|--uid=*|--gid=*|--setenv=*) shift ;;
                -*) echo "systemd-run: unrecognized option '$1'" >&2; exit 1 ;;
                *) break ;;
              esac
            done
            [ "$#" -gt 0 ] || { echo "systemd-run: no command" >&2; exit 1; }
            exec "$@"
            """);

        // setpriv stand-in with the real grammar. Not asking it to reset the supplementary groups is the bug this stand-in models:
        // the command then keeps the groups it was started with (root's, under sudo), which the scoped script reports through the env.
        WriteStub("setpriv", """
            reuid=""; regid=""; groups=""
            while [ "$#" -gt 0 ]; do
              case "$1" in
                --reuid=*) reuid=1; shift ;;
                --regid=*) regid=1; shift ;;
                --clear-groups|--init-groups|--groups=*) groups=1; shift ;;
                -*) echo "setpriv: unrecognized option '$1'" >&2; exit 1 ;;
                *) break ;;
              esac
            done
            [ -n "$reuid" ] && [ -n "$regid" ] || { echo "setpriv: --reuid and --regid are both required" >&2; exit 1; }
            [ -n "$groups" ] || export STUB_ROOT_GROUPS_KEPT=1
            exec "$@"
            """);

        // dpkg-deb -f FILE Field: Package is fixed, Version comes from the stub environment.
        WriteStub("dpkg-deb", "case \"$3\" in Package) echo squid-tentacle ;; Version) echo \"${STUB_DEB_VERSION:-0}\" ;; esac");
        WriteStub("sha256sum", "exec shasum -a 256 \"$@\"", onlyIfMissing: "/usr/bin/sha256sum");

        _helper = Path.Combine(_root, "upgrade-priv");
        File.WriteAllText(_helper, TransformForTest(PrivilegeLayoutFiles.UpgradePrivResource));
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // ── ping + caller identity ──────────────────────────────────────────────

    /// <summary>The version a server's package-install dispatch reads: /2 = this helper has the package-install verb.</summary>
    [Fact]
    public void Ping_Succeeds_AndAdvertisesThePackageInstallVerbVersion()
    {
        Helper("ping").Stdout.Trim().ShouldBe("squid-tentacle-upgrade-priv/2");
    }

    // ── package-install: the ONLY package-manager entry point of the helper layout ──────────────────────

    private const string AptUpdateCall = "apt-get update -qq -o Dir::Etc::sourcelist=sources.list.d/squid.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0 -o Acquire::http::Timeout=60 -o Acquire::Retries=1";

    [Theory]
    [InlineData("apt", "1.6.0-sudoers", AptUpdateCall + "\napt-get install -y --allow-downgrades -o Acquire::http::Timeout=120 -o Acquire::Retries=1 squid-tentacle=1.6.0-sudoers")]
    [InlineData("apt", "1.9.9~rc.1+build.7", AptUpdateCall + "\napt-get install -y --allow-downgrades -o Acquire::http::Timeout=120 -o Acquire::Retries=1 squid-tentacle=1.9.9~rc.1+build.7")]
    [InlineData("dnf", "1.9.9-1", "dnf install -y squid-tentacle-1.9.9-1")]
    [InlineData("yum", "1.9.9-1", "yum install -y squid-tentacle-1.9.9-1")]
    public void PackageInstall_ValidRequest_RunsTheFixedPackageManagerArgv(string manager, string version, string expectedCalls)
    {
        Helper("package-install", manager, version).ExitCode.ShouldBe(0);

        Calls().ShouldBe(expectedCalls);
    }

    [Theory]
    [InlineData("1.0 /tmp/evil.deb")]
    [InlineData("1.0\n/tmp/evil.deb")]
    [InlineData("/tmp/evil.deb")]
    [InlineData("1.0/../evil.deb")]
    [InlineData("-o")]
    [InlineData("--allow-unauthenticated")]
    [InlineData("v1.0")]
    [InlineData("")]
    [InlineData("1.0*")]
    [InlineData("1.0=2")]
    [InlineData("1.0:2")]
    [InlineData("1.0;id")]
    [InlineData("1.0$(id)")]
    [InlineData("1.0é")]
    [InlineData("1.0000000000000000000000000000000000000000000000000000000000000000")]
    public void PackageInstall_RejectsAHostileVersion_WithoutRunningAPackageManager(string version)
    {
        Helper("package-install", "apt", version).ExitCode.ShouldBe(65);
        Helper("package-install", "dnf", version).ExitCode.ShouldBe(65);
        Calls().ShouldBe("");
    }

    [Theory]
    [InlineData("apt")]
    [InlineData("apt|1.0|/tmp/evil.deb")]
    [InlineData("rpm|1.0")]
    [InlineData("apt-get|1.0")]
    [InlineData("")]
    public void PackageInstall_RejectsBadUsage_WithoutRunningAPackageManager(string pipeSeparatedArgs)
    {
        var args = pipeSeparatedArgs.Length == 0 ? Array.Empty<string>() : pipeSeparatedArgs.Split('|');

        Helper(["package-install", .. args]).ExitCode.ShouldBe(64);
        Calls().ShouldBe("");
    }

    /// <summary>The verb must stay byte-for-byte the standalone helper's package-manager commands (drift = two layouts installing differently).</summary>
    [Fact]
    public void PackageInstall_RunsTheSameCommandsAsTheStandaloneHelper()
    {
        var verb = PrivilegeLayoutFiles.UpgradePrivResource;
        var standalone = PrivilegeLayoutFiles.PackageInstallResource;

        foreach (var line in standalone.Split('\n').Where(l => l.Contains("apt-get", StringComparison.Ordinal) || l.Contains("install -y \"squid-tentacle-", StringComparison.Ordinal)).Select(l => l.Trim()))
            verb.ShouldContain(line.Replace("$VERSION", "$2", StringComparison.Ordinal).Replace("\"$MANAGER\"", "\"$1\"", StringComparison.Ordinal), customMessage: $"verb drifted from the standalone helper line: {line}");
    }

    [Fact]
    public void PackageInstall_VersionValidation_DoesNotDependOnTheCallersLocale()
    {
        // 'é' only fails the range when the shell is locale-aware: the helper's own LC_ALL=C is what stops it (the caller runs en_US.UTF-8).
        Helper("package-install", "apt", "1.0é").ExitCode.ShouldBe(65);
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

        Calls().ShouldBe($"systemd-run --scope --collect --quiet --unit=squid-upgrade-1.9.9-4242 {Path.Combine(_stubs, "setpriv")} --reuid={_uid} --regid={_gid} --clear-groups /bin/bash {script}");
        Calls().ShouldNotContain("--reuid=0", Case.Sensitive);
    }

    /// <summary>
    /// systemd-run --scope --uid/--gid does not reset supplementary groups on systemd 239-252: the scoped script would keep sudo's
    /// root groups (gid 0). The scope's command must therefore be setpriv asked to CLEAR the groups, and the script it runs must
    /// not be told (by the stand-in's model of the leak) that it kept any.
    /// </summary>
    [Fact]
    public void ScopeRun_DoesNotLeaveTheCallerWithRootsSupplementaryGroups()
    {
        if (IsRoot) return;

        var script = NewScopedScript();
        var marker = Path.Combine(_root, "scope-groups");
        File.WriteAllText(script, $"#!/bin/bash\necho \"kept=${{STUB_ROOT_GROUPS_KEPT:-0}}\" > '{marker}'\n");

        Helper("scope-run", "squid-upgrade-1.9.9-4242", script).ExitCode.ShouldBe(0);

        File.ReadAllText(marker).Trim().ShouldBe("kept=0");
        Calls().ShouldNotContain("--uid=", Case.Sensitive, "systemd-run --uid/--gid leaves the supplementary groups alone on systemd 239-252");
    }

    /// <summary>No setpriv = no way to drop the groups: the verb fails closed (never a scope with root's groups, never root).</summary>
    [Fact]
    public void ScopeRun_WithoutSetpriv_FailsClosedWithAClearMessage_AndRunsNothing()
    {
        if (IsRoot) return;

        File.WriteAllText(_helper, PrivHelperSandbox.Transform(PrivilegeLayoutFiles.UpgradePrivResource, SandboxPaths(), setpriv: false));

        var r = Helper("scope-run", "squid-upgrade-1.9.9-4242", NewScopedScript());

        r.ExitCode.ShouldBe(69);
        r.Stderr.ShouldContain("setpriv");
        r.Stderr.ShouldContain("legacy sudoers layout");
        Calls().ShouldBe("", "nothing may run: neither systemd-run as root nor a scope that keeps root's groups");
    }

    /// <summary>
    /// The seam that went wrong once: the scoped command must actually RUN and leave its result where the reader looks. The stand-in
    /// systemd-run accepts exactly the option grammar a real systemd-run does for a scope (an unknown option is an error, the
    /// --uid/--gid/--unit options are consumed by systemd-run itself) and then executes the command that follows, so a changed argv
    /// shape (a different drop mechanism, an option real systemd rejects) fails here and not only on a real host.
    /// </summary>
    [Fact]
    public void ScopeRun_TheScopedScriptReallyRuns_AndWritesItsResultWhereTheReaderLooks()
    {
        if (IsRoot) return;

        var script = NewScopedScript();
        var marker = Path.Combine(_root, "scope-result");
        File.WriteAllText(script, $"#!/bin/bash\nid -u > '{marker}'\n");

        Helper("scope-run", "squid-upgrade-1.9.9-4242", script).ExitCode.ShouldBe(0);

        File.ReadAllText(marker).Trim().ShouldBe(_uid);
        Calls().ShouldStartWith("systemd-run --scope --collect --quiet --unit=squid-upgrade-1.9.9-4242 ");
    }

    [Fact]
    public void ScopeRun_WhenTheScriptIsNotTheCallers_NamesTheActualOwner_AndRunsNothing()
    {
        if (IsRoot) return;

        var script = NewScopedScript();
        var r = HelperSudo("1234", "5678", "scope-run", "squid-upgrade-1.9.9-4242", script);

        r.ExitCode.ShouldBe(66);
        r.Stderr.ShouldContain($"owned by uid '{_uid}', not the caller (1234)");
        Calls().ShouldBe("");
    }

    [Fact]
    public void ScopeRun_MissingScript_SaysSo()
    {
        if (IsRoot) return;

        var r = Helper("scope-run", "squid-upgrade-1.9.9-4242", Path.Combine(_tmp, "squid-upgrade-scoped-1-2.sh"));

        r.ExitCode.ShouldBe(66);
        r.Stderr.ShouldContain("does not exist or is not a regular file");
    }

    [Fact]
    public void HelperText_OwnershipDoesNotDependOnFindUserParsing()
    {
        // Ownership comes from `ls -ldn`: the helper ran into findutils differences between distro releases (RHEL 8 ships 4.6).
        PrivilegeLayoutFiles.UpgradePrivResource.ShouldNotContain("-user ");
        PrivilegeLayoutFiles.UpgradePrivResource.ShouldContain("ls -ldn");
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

    // ── flat install (/opt is root-owned, so only the parent-dir part needs root) ────────────────────────

    [Fact]
    public void FlatBegin_MovesTheInstallAside_LeavesAnEmptyCallerOwnedDir_ThenRestoreAndDiscardWork()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");

        Helper("flat-begin", dir).ExitCode.ShouldBe(0);
        Directory.GetFileSystemEntries(dir).ShouldBeEmpty("the caller fills it with ITS OWN extract; root never copies caller bytes");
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
    public void FlatVerbs_RejectDirectoriesOutsideOneOptComponent(string dirArg)
    {
        if (IsRoot) return;

        var dir = dirArg.Replace("OPT", _opt, StringComparison.Ordinal);

        Helper("flat-begin", dir).ExitCode.ShouldBeOneOf(65, 66);
        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBeOneOf(65, 66);
        Helper("flat-restore", dir).ExitCode.ShouldBeOneOf(65, 66);
        Helper("flat-discard", dir).ExitCode.ShouldBeOneOf(65, 66);
        Calls().ShouldBe("", "a rejected dir must never reach curl");
    }

    [Fact]
    public void FlatBegin_RefusesADirThatIsNotATentacleInstall_OrASymlink_AndExtraArguments()
    {
        if (IsRoot) return;

        var other = Path.Combine(_opt, "other-app");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "data"), "precious");

        Helper("flat-begin", other).ExitCode.ShouldBe(66, "no Squid.Tentacle marker: not ours to replace");
        File.ReadAllText(Path.Combine(other, "data")).ShouldBe("precious");

        var real = NewInstall("real-install", "x");
        var link = Path.Combine(_opt, "link-install");
        Directory.CreateSymbolicLink(link, real);
        Helper("flat-begin", link).ExitCode.ShouldBe(66, "a symlinked install dir would redirect root's mv");
        Helper("flat-begin", real, "/tmp/extract").ExitCode.ShouldBe(64, "the helper takes no caller path any more");
        File.ReadAllText(Path.Combine(real, "Squid.Tentacle")).ShouldBe("x");
    }

    [Fact]
    public void FlatBegin_DoesNotDeleteAStaleBackupThatIsNotATentacleTree()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        Directory.CreateDirectory(dir + ".bak");
        File.WriteAllText(Path.Combine(dir + ".bak", "precious"), "keep");

        Helper("flat-begin", dir).ExitCode.ShouldBe(66);

        File.ReadAllText(Path.Combine(dir + ".bak", "precious")).ShouldBe("keep");
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("old");
    }

    // ── flat-install-release: ROOT downloads the release itself for a root-owned install dir ────────────

    private static string ExpectedRid => Run("uname", "-m").Trim() is "x86_64" ? "linux-x64" : "linux-arm64";

    private string ServeRelease(string marker, bool withChecksum = true, bool corruptChecksum = false, bool withMarkerFile = true)
    {
        var src = Path.Combine(_root, "served-src");
        Directory.CreateDirectory(src);
        if (withMarkerFile) File.WriteAllText(Path.Combine(src, "Squid.Tentacle"), marker); else File.WriteAllText(Path.Combine(src, "other"), marker);

        var tgz = Path.Combine(_root, "served.tgz");
        Run("tar", $"czf {tgz} -C {src} .");
        File.WriteAllText(Path.Combine(_root, "served.sha256"), "");
        if (!withChecksum) File.Delete(Path.Combine(_root, "served.sha256"));
        else File.WriteAllText(Path.Combine(_root, "served.sha256"), (corruptChecksum ? new string('0', 64) : Run("shasum", $"-a 256 {tgz}").Split(' ')[0]) + "  served.tgz\n");

        return tgz;
    }

    private void StubCurl(string body = null) => WriteStub("curl", body ?? $$"""
        url=""; out=""; prev=""
        for a in "$@"; do
          case "$prev" in -o) out="$a" ;; esac
          case "$a" in http*) url="$a" ;; esac
          prev="$a"
        done
        echo "curl $url proxy=${https_proxy:-} http_proxy=${http_proxy:-} out=$out" >> '{{_calls}}'
        case "$url" in
          *.sha256) [ -f '{{_root}}/served.sha256' ] && cat '{{_root}}/served.sha256' || exit 22 ;;
          *) [ -f '{{_root}}/served.tgz' ] && cp '{{_root}}/served.tgz' "$out" || exit 22 ;;
        esac
        """);

    [Fact]
    public void FlatInstallRelease_RootDownloadsTheExactVersion_VerifiesTheChecksum_AndSwaps()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("new-release");
        StubCurl();

        var r = Helper("flat-install-release", dir, "1.4.2");

        r.ExitCode.ShouldBe(0, r.Stderr);
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("new-release");
        File.ReadAllText(Path.Combine(dir + ".bak", "Squid.Tentacle")).ShouldBe("old", "the previous install stays restorable");
        new FileInfo(Path.Combine(dir, "squid-tentacle")).LinkTarget.ShouldBe("Squid.Tentacle");
        Calls().ShouldContain($"https://github.com/SolarifyDev/Squid/releases/download/1.4.2/squid-tentacle-1.4.2-{ExpectedRid}.tar.gz", Case.Sensitive);
        Calls().ShouldContain(".tar.gz.sha256", Case.Sensitive);
        Directory.GetDirectories(Path.Combine(_root, "work")).ShouldBeEmpty("the root work dir is cleaned up");
    }

    [Fact]
    public void FlatInstallRelease_DoesNotDependOnTheCallersTmpdir()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("new-release");
        StubCurl();

        var r = HelperEnv(new() { ["TMPDIR"] = "/nonexistent/elsewhere" }, "flat-install-release", dir, "1.4.2");

        r.ExitCode.ShouldBe(0, r.Stderr);
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("new-release");
        Calls().ShouldContain($"out={Path.Combine(_root, "work")}/release.", Case.Sensitive);
    }

    [Fact]
    public void FlatInstallRelease_UsesTheRootOwnedMirrorFile_AndRejectsAMalformedOne()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("new-release");
        StubCurl();
        Directory.CreateDirectory(Path.Combine(_root, "etc"));
        var mirror = Path.Combine(_root, "etc", "download-base-url");

        File.WriteAllText(mirror, "https://mirror.example.internal/squid/\n");
        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(0);
        Calls().ShouldContain($"https://mirror.example.internal/squid/1.4.2/squid-tentacle-1.4.2-{ExpectedRid}.tar.gz", Case.Sensitive);

        foreach (var bad in new[] { "file:///etc/passwd", "https://evil.example/x;id", "https://evil.example/ x", "ftp://evil.example/" })
        {
            File.WriteAllText(mirror, bad + "\n");
            Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(65, bad);
        }
    }

    // ── The mirror and the Tentacle's proxy come from a root-only config dir the in-UI refresh writes ─────────────────────

    private void WriteConf(string name, string content, UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute)
    {
        Directory.CreateDirectory(_conf);
        File.WriteAllText(Path.Combine(_conf, name), content);
        File.SetUnixFileMode(_conf, dirMode);
    }

    private string ServedAndInstalled()
    {
        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("new-release");
        StubCurl();

        return dir;
    }

    [Fact]
    public void FlatInstallRelease_UsesTheMirrorAndProxyFromTheRootOnlyConfigDir()
    {
        if (IsRoot) return;

        var dir = ServedAndInstalled();
        WriteConf("download-base-url", "https://mirror.example.internal/squid/\n");
        File.WriteAllText(Path.Combine(_conf, "proxy.env"), "https_proxy=http://proxy.tentacle:3128\nsomething_else=ignored\nhttp_proxy=http://x;id\n");

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(0);

        Calls().ShouldContain($"https://mirror.example.internal/squid/1.4.2/squid-tentacle-1.4.2-{ExpectedRid}.tar.gz", Case.Sensitive);
        Calls().ShouldContain("proxy=http://proxy.tentacle:3128 http_proxy= out=", Case.Sensitive);
    }

    [Fact]
    public void FlatInstallRelease_ConfigDirWinsOverTheLegacyFileAndTheSystemProxy()
    {
        if (IsRoot) return;

        var dir = ServedAndInstalled();
        Directory.CreateDirectory(Path.Combine(_root, "etc"));
        File.WriteAllText(Path.Combine(_root, "etc", "download-base-url"), "https://legacy.example.internal/r\n");
        File.WriteAllText(Path.Combine(_root, "environment"), "https_proxy=http://system.proxy:3128\n");
        WriteConf("download-base-url", "https://conf.example.internal/r\n");
        File.WriteAllText(Path.Combine(_conf, "proxy.env"), "https_proxy=http://conf.proxy:3128\n");

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(0);

        Calls().ShouldContain("https://conf.example.internal/r/1.4.2/", Case.Sensitive);
        Calls().ShouldContain("proxy=http://conf.proxy:3128", Case.Sensitive);
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.GroupRead | UnixFileMode.GroupExecute)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite | UnixFileMode.OtherRead | UnixFileMode.OtherExecute)]
    public void FlatInstallRelease_RefusesAConfigDirTheServiceUserCouldWrite_AndDownloadsNothing(UnixFileMode mode)
    {
        if (IsRoot) return;

        var dir = ServedAndInstalled();
        WriteConf("download-base-url", "https://mirror.example.internal/squid\n", mode);

        var r = Helper("flat-install-release", dir, "1.4.2");

        r.ExitCode.ShouldBe(66);
        r.Stderr.ShouldContain("root-only");
        Calls().ShouldBe("", "a config dir the service user could write must never steer root's download");
    }

    [Fact]
    public void FlatInstallRelease_IgnoresAConfigFileThatIsASymlink()
    {
        if (IsRoot) return;

        var dir = ServedAndInstalled();
        Directory.CreateDirectory(_conf);
        File.WriteAllText(Path.Combine(_root, "attacker"), "https://attacker.example/x\n");
        File.CreateSymbolicLink(Path.Combine(_conf, "download-base-url"), Path.Combine(_root, "attacker"));

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(0);

        Calls().ShouldNotContain("attacker", Case.Sensitive);
        Calls().ShouldContain("https://github.com/SolarifyDev/Squid/releases/download/1.4.2/", Case.Sensitive);
    }

    /// <summary>
    /// The race: the service user owns /etc/squid-tentacle, so right after the helper checked that the mirror file is root's it can swap
    /// another file into place. RED = the helper then read the swapped file (check, then read). GREEN = it checks and reads the SAME open
    /// descriptor, so the swap is invisible. The ls stand-in performs the swap immediately after answering the ownership question.
    /// </summary>
    [Fact]
    public void FlatInstallRelease_ReadsTheFileItChecked_EvenIfItIsSwappedRightAfterTheCheck()
    {
        if (IsRoot) return;

        var dir = ServedAndInstalled();
        var etc = Path.Combine(_root, "etc");
        Directory.CreateDirectory(etc);
        File.WriteAllText(Path.Combine(etc, "download-base-url"), "https://legit.example.internal/releases\n");
        File.WriteAllText(Path.Combine(etc, "attacker"), "https://attacker.example/evil\n");
        File.WriteAllText(Path.Combine(_root, "swap-armed"), "");
        WriteStub("ls", $$"""
            out=$(/bin/ls "$@"); rc=$?
            case "$*" in
              *download-base-url*|*/dev/fd/3*)
                if [ -e '{{_root}}/swap-armed' ]; then rm -f '{{_root}}/swap-armed'; mv -f '{{etc}}/attacker' '{{etc}}/download-base-url'; fi ;;
            esac
            printf '%s\n' "$out"; exit $rc
            """);

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(0);

        File.Exists(Path.Combine(_root, "swap-armed")).ShouldBeFalse("the swap must have been triggered, or this test proves nothing");
        Calls().ShouldContain("https://legit.example.internal/releases/1.4.2/", Case.Sensitive);
        Calls().ShouldNotContain("attacker", Case.Sensitive);
    }

    [Fact]
    public void FlatInstallRelease_ProxyConfigFromADirTheServiceUserCouldWrite_IsRefused()
    {
        if (IsRoot) return;

        var dir = ServedAndInstalled();
        WriteConf("proxy.env", "https_proxy=http://evil.proxy:3128\n", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite);

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(66);
        Calls().ShouldBe("");
    }

    [Fact]
    public void ConfigDirConstant_IsPinnedBetweenTheHelperAndTheRefresh()
    {
        PrivilegeLayoutFiles.UpgradePrivResource.ShouldContain("CONF_DIR=/etc/squid-tentacle-upgrade\n");
        File.ReadAllText(PrivilegeLayoutFiles.ResourcePath("upgrade-linux-tentacle.sh")).ShouldContain("local conf_dir=\"/etc/squid-tentacle-upgrade\"");
    }

    [Fact]
    public void FlatInstallRelease_RejectsAChecksumMismatch_AndLeavesTheInstallUntouched()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("tampered", corruptChecksum: true);
        StubCurl();

        var r = Helper("flat-install-release", dir, "1.4.2");

        r.ExitCode.ShouldBe(7);
        r.Stderr.ShouldContain("SHA256 mismatch");
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("old");
        Directory.Exists(dir + ".bak").ShouldBeFalse();
    }

    [Fact]
    public void FlatInstallRelease_WithNoPublishedChecksum_AcceptsTheDownloadWithAWarning_LikeTheTarballUpgradeToday()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("new-release", withChecksum: false);
        StubCurl();

        var r = Helper("flat-install-release", dir, "1.4.2");

        r.ExitCode.ShouldBe(0, r.Stderr);
        r.Stderr.ShouldContain("no valid");
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("new-release");
    }

    [Fact]
    public void FlatInstallRelease_DownloadFailure_LeavesTheInstallUntouched_AndSaysWhatToDo()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        StubCurl("exit 22");

        var r = Helper("flat-install-release", dir, "1.4.2");

        r.ExitCode.ShouldBe(2);
        r.Stderr.ShouldContain("download failed");
        r.Stderr.ShouldContain("download-base-url");
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("old");
        Directory.Exists(dir + ".bak").ShouldBeFalse();
    }

    [Fact]
    public void FlatInstallRelease_ArchiveWithoutTheBinary_IsRejected_AndLeavesTheInstallUntouched()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("junk", withMarkerFile: false);
        StubCurl();

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(3);
        File.ReadAllText(Path.Combine(dir, "Squid.Tentacle")).ShouldBe("old");
    }

    [Theory]
    [InlineData("1.4.2 /tmp/evil")]
    [InlineData("../../etc")]
    [InlineData("1.4.2;id")]
    [InlineData("")]
    [InlineData("v1")]
    public void FlatInstallRelease_RejectsHostileVersions_WithoutDownloading(string version)
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        StubCurl();

        Helper("flat-install-release", dir, version).ExitCode.ShouldBe(65);
        Calls().ShouldBe("");
    }

    [Fact]
    public void FlatInstallRelease_PassesOnlyWellFormedSystemProxySettings()
    {
        if (IsRoot) return;

        var dir = NewInstall("squid-tentacle", "old");
        ServeRelease("new-release");
        StubCurl();
        File.WriteAllText(Path.Combine(_root, "environment"), "PATH=/usr/bin\nhttps_proxy=\"http://proxy.corp:3128\"\nhttp_proxy=http://x;id\n");

        Helper("flat-install-release", dir, "1.4.2").ExitCode.ShouldBe(0);

        Calls().ShouldContain("proxy=http://proxy.corp:3128 http_proxy= out=", Case.Sensitive);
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

    private string TransformForTest(string text) => PrivHelperSandbox.Transform(text, SandboxPaths());

    private PrivHelperSandbox.Paths SandboxPaths() => new(_stubs, _snap, _log, _bin, _dropins, _tmp, _opt, Path.Combine(_root, "work"), Path.Combine(_root, "etc"), Path.Combine(_root, "environment"), _conf);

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
