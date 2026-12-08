using System.Diagnostics;
using Squid.Core.Services.Machines.Upgrade.Methods;
using Xunit.Abstractions;

namespace Squid.LinuxTentacleE2ETests;

/// <summary>
/// Producer → consumer seam for the in-UI upgrade's sudo privileges, against
/// REAL sudo implementations. The producer is the sudoers + root-owned helper
/// block of <c>deploy/scripts/install-tentacle.sh</c> (extracted verbatim and
/// run as root); the consumer is the bash the server actually renders
/// (<see cref="AptUpgradeMethod"/> / <see cref="YumUpgradeMethod"/>) and the
/// real <c>upgrade-priv</c> helper, run as the service user through the
/// container's own sudo.
///
/// <para>Each case is a throwaway container: classic sudo 1.8.31 / 1.9.5p2 /
/// 1.9.15p5 / 1.9.17p2 and sudo-rs 0.2.13 (Ubuntu 26.04 default) / 0.2.5
/// (Debian 13 opt-in). The grant is wildcard-free (sudo-rs rejects wildcards in
/// arguments) and is ONLY the bare-path upgrade-priv helper plus fixed-argument mkdir/fuser:
/// every generic escalation the old file granted (<c>systemd-run ... *</c>,
/// wildcard apt/dpkg/dnf/mv/chown rules) must be denied by the real sudo.</para>
///
/// <para>Package managers and systemd-run are root-owned argv-recording stubs
/// inside the container, so the assertions are on exactly what sudo let
/// through — no package repo is contacted.</para>
///
/// <para>Tier: 🟢 High (Rule 12.4) for the sudo boundary — real installer
/// bytes, real visudo, real sudo, real rendered snippets, real helper. The
/// package-manager execution itself is stubbed; the real dnf/apt run through
/// the helpers is covered by <c>e2e-upgrade-matrix.yml</c>.</para>
/// </summary>
[Trait("Category", LinuxTentacleE2ECategories.SudoersCompat)]
public sealed class SudoersCompatibilityE2ETests
{
    private const string TargetVersion = "1.9.9";

    private readonly ITestOutputHelper _testOutput;

    public SudoersCompatibilityE2ETests(ITestOutputHelper testOutput) { _testOutput = testOutput; }

    private const string ExpectedAptArgv =
        "apt-get[update][-qq][-o][Dir::Etc::sourcelist=sources.list.d/squid.list][-o][Dir::Etc::sourceparts=-][-o][APT::Get::List-Cleanup=0][-o][Acquire::http::Timeout=60][-o][Acquire::Retries=1]|" +
        "apt-get[install][-y][--allow-downgrades][-o][Acquire::http::Timeout=120][-o][Acquire::Retries=1][squid-tentacle=1.9.9]|";

    private const string ExpectedDnfArgv = "dnf[install][-y][squid-tentacle-1.9.9-1]|";

    private const string AptPrepare = "apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq sudo passwd >/dev/null";
    private const string DnfPrepare = "dnf install -y -q sudo util-linux shadow-utils";

    private sealed record SudoHost(string BaseImage, string Prepare, string Flavour);

    private static readonly Dictionary<string, SudoHost> Hosts = new()
    {
        ["ubuntu-26.04-sudo-rs-0.2.13"] = new("ubuntu:26.04", AptPrepare, "default"),
        ["ubuntu-26.04-sudo.ws-1.9.17"] = new("ubuntu:26.04", AptPrepare, "ws"),
        ["ubuntu-24.04-sudo-1.9.15"] = new("ubuntu:24.04", AptPrepare, "default"),
        ["ubuntu-20.04-sudo-1.8.31"] = new("ubuntu:20.04", AptPrepare, "default"),
        ["rockylinux-8-sudo-1.9.5"] = new("rockylinux:8", DnfPrepare, "default"),
        ["rockylinux-9-sudo-1.9.17"] = new("rockylinux:9", DnfPrepare, "default"),
        // sudo-rs < 0.2.13 reads a trailing '*' literally; the grant has none, so it works there too.
        ["debian-13-sudo-rs-0.2.5"] = new("debian:13", AptPrepare + " && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq sudo-rs >/dev/null", "cargo")
    };

    [Theory]
    [InlineData("ubuntu-26.04-sudo-rs-0.2.13")]
    [InlineData("ubuntu-26.04-sudo.ws-1.9.17")]
    [InlineData("ubuntu-24.04-sudo-1.9.15")]
    [InlineData("ubuntu-20.04-sudo-1.8.31")]
    [InlineData("rockylinux-8-sudo-1.9.5")]
    [InlineData("rockylinux-9-sudo-1.9.17")]
    [InlineData("debian-13-sudo-rs-0.2.5")]
    public void InstalledSudoers_ServerRenderedSnippets_GrantOnlySquidTentaclePackageInstall(string hostName)
    {
        if (!DockerAvailable()) return;

        var host = Hosts[hostName];

        using var ctx = new SeamContext(hostName);

        var (output, results) = ctx.Run(host);

        _testOutput.WriteLine(output);

        string R(string key) => results.TryGetValue(key, out var v) ? v : "<missing>";
        string Diag(string what) => $"[{hostName}] {what}. Rerun manually: see the container output below.\n\n{output}";

        R("installer_rc").ShouldBe("0", Diag("the installer's sudoers block must not abort the install"));
        R("installed_sudoers").ShouldBe("1", Diag("the wildcard-free sudoers file must pass this host's visudo on EVERY sudo implementation (no CORE/LEGACY split any more)"));
        R("helper_present").ShouldBe("0", Diag("the helper layout installs NO standalone package-install helper and grants none: package installation goes only through upgrade-priv, so an old server fails before it changes anything"));
        R("priv_stat").ShouldBe("root:root:755", Diag("the upgrade-priv helper must be root-owned and not writable by the service user"));
        R("helper_dir_stat").ShouldBe("root:root:755", Diag("the helpers' directory must be root-owned so the service user cannot swap a helper"));
        R("installer_warned_helper").ShouldBe("0", Diag("the installer must not probe a standalone helper in the helper layout"));
        R("installer_warned_priv").ShouldBe("0", Diag("the bare-path upgrade-priv rule must match on every sudo, for both ping and package-install"));
        R("stale_rollback_removed").ShouldBe("1", Diag("a service-owned rollback dir left by an older installer feeds a root dpkg and must be removed"));
        R("sudoers_has_wildcard").ShouldBe("0", Diag("no rule of the installed file may contain a wildcard"));
        R("sudoers_has_systemd_run").ShouldBe("0", Diag("sudo systemd-run is a generic root escalation for every deployment script"));

        // New server: the upgrade-priv package-install verb works on every sudo, with the exact argv.
        R("new_apt").ShouldBe("1", Diag("server-rendered apt snippet must install through the upgrade-priv package-install verb"));
        R("new_apt_argv").ShouldBe(ExpectedAptArgv, Diag("the verb must run exactly the targeted apt-get update + pinned install"));
        R("new_yum").ShouldBe("1", Diag("server-rendered yum snippet must install through the upgrade-priv package-install verb"));
        R("new_yum_argv").ShouldBe(ExpectedDnfArgv, Diag("the verb must run exactly 'dnf install -y squid-tentacle-V-R'"));

        // Old server (1.9.9 - 1.9.12, FROZEN install blocks) against this layout: it names the standalone helper or the legacy wildcard
        // commands, neither is granted. Each must be DENIED (never prompt/hang) and no package manager may run: the old server fails
        // BEFORE changing anything on disk, instead of installing the new package and then failing at the scope hand-off.
        foreach (var old in new[] { "old_apt", "old_yum", "old_apt_stale_helper", "old_yum_stale_helper" })
        {
            R(old).ShouldBe("0", Diag($"{old}: an old server's install block must be denied by this layout"));
            R($"{old}_argv").ShouldBe("", Diag($"{old}: nothing may reach a package manager (and a stale helper file must not be executed): the host must be untouched"));
        }

        // Least privilege: the helpers refuse anything but their fixed shapes.
        foreach (var (probe, rc) in new[] { ("inject_space", "65"), ("inject_newline", "65"), ("inject_path", "65"), ("inject_option", "65"), ("extra_arg", "64"), ("unknown_mgr", "64") })
        {
            R(probe).ShouldBe(rc, Diag($"the package-install verb must reject '{probe}' with exit {rc}"));
            R($"{probe}_ran").ShouldBe("0", Diag($"'{probe}' must never reach a package manager"));
        }

        // The escalations the old file granted: denied by the REAL sudo, nothing ran.
        foreach (var probe in new[] { "standalone_helper_denied", "other_package", "scope", "scope_shell", "local_deb", "local_rpm", "rpm_downgrade", "dpkg_snapshot", "chown_status", "mv_wildcard", "helper_tamper", "priv_tamper" })
        {
            R(probe).ShouldNotBe("0", Diag($"the service user must be denied '{probe}'"));
            R($"{probe}_ran").ShouldBe("0", Diag($"'{probe}' must never run anything privileged"));
        }

        // upgrade-priv under real sudo.
        R("priv_ping").ShouldBe("0", Diag("sudo must grant upgrade-priv (bare path)"));

        foreach (var probe in new[] { "priv_bad_unit", "priv_bad_action", "priv_bad_verb", "priv_scope_bad_path", "priv_scope_traversal", "priv_flat_outside", "priv_release_outside", "priv_release_evil", "priv_snapshot_evil", "priv_rollback_evil" })
        {
            R(probe).ShouldBeOneOf(["64", "65", "66"], Diag($"upgrade-priv must refuse '{probe}'"));
            R($"{probe}_ran").ShouldBe("0", Diag($"'{probe}' must never reach systemctl/systemd-run/apt/dpkg"));
        }

        R("priv_scope_ok").ShouldBe("0", Diag("a scope-run for the caller's own scoped script must succeed"));
        System.Text.RegularExpressions.Regex.IsMatch(R("priv_scope_argv"), @"^systemd-run\[--scope\]\[--collect\]\[--quiet\]\[--unit=squid-upgrade-1\.9\.9-1\]\[/(usr/)?s?bin/setpriv\]\[--reuid=\d+\]\[--regid=\d+\]\[--clear-groups\]\[/bin/bash\]\[/tmp/squid-upgrade-scoped-1-2\.sh\]\|$")
            .ShouldBeTrue(Diag($"systemd-run must receive exactly the scope argv real systemd 239+ accepts (setpriv does the drop), got: {R("priv_scope_argv")}"));
        R("priv_scope_uid").ShouldBe(R("service_uid"), Diag("the scope must run AS THE SERVICE USER, never root: this is what replaced 'sudo systemd-run *'"));
        R("priv_scope_uid").ShouldNotBe("0", Diag("a root scope is a root shell for any deployment script"));

        // The scoped script's OWN id output, produced by this distro's REAL setpriv: uid, gid and every supplementary group.
        R("priv_scope_gid").ShouldBe(R("service_gid"), Diag("the scope must run with the service user's primary group"));
        R("priv_scope_gid").ShouldNotBe("0", Diag("a gid-0 scope can read root-group files"));
        R("priv_scope_groups").Split(' ', StringSplitOptions.RemoveEmptyEntries).ShouldNotContain("0", Diag($"the scope kept root's supplementary group (gid 0): `id -G` printed '{R("priv_scope_groups")}'. systemd-run --uid/--gid does not reset groups on systemd 239-252"));
        R("priv_scope_groups").ShouldBe(R("service_gid"), Diag("the scope must hold NO supplementary group at all, only the service user's primary gid"));

        // The probe is sensitive: the same real setpriv without a group option (the old behaviour) keeps gid 0 (or refuses the form).
        R("control_groups_without_clear").ShouldBeOneOf(["leaks_root_group", "refused"], Diag("control: without --clear-groups the root group must be visible, otherwise this test could not detect the leak"));

        // No setpriv on the host: fail closed (never a root scope, never root's groups), nothing ran.
        R("priv_scope_no_setpriv").ShouldBe("69", Diag("scope-run without setpriv must fail closed with exit 69"));
        R("priv_scope_no_setpriv_ran").ShouldBe("0", Diag("nothing may run when the group drop is impossible"));

        // Root-run release download under REAL root, sudo and /dev/fd: the mirror and the Tentacle's proxy come only from the root-only
        // config dir (or a root-owned legacy file); nothing the service user owns can steer it. The curl stand-in records URL and proxy.
        const string github = "https://github.com/SolarifyDev/Squid/releases/download/1.9.9/";
        R("release_default_rc").ShouldBe("2", Diag("with no config the root download targets the default release host (the stand-in curl fails it, exit 2)"));
        R("release_default_url").ShouldStartWith(github, customMessage: Diag("default release URL"));
        R("release_conf_url").ShouldStartWith("https://mirror.example.com/squid/releases/1.9.9/", customMessage: Diag("the mirror in the root-only config dir must be used by the root download"));
        R("release_conf_proxy").ShouldBe("https_proxy=http://proxy.example.com:3128", Diag("the Tentacle's proxy from the root-only config dir must reach root's curl (and nothing else in the file)"));
        R("release_legacy_service_owned_url").ShouldStartWith(github, customMessage: Diag("a mirror file the SERVICE USER owns must be ignored: it would let any deployment script steer root's download"));
        R("release_legacy_root_owned_url").ShouldStartWith("https://legacy-mirror.example.com/releases/1.9.9/", customMessage: Diag("a root-owned legacy mirror file must keep working (existing air-gapped hosts)"));
        R("release_conf_group_writable_rc").ShouldBe("66", Diag("a config dir that group/others can write must be refused"));
        R("release_conf_group_writable_url").ShouldBe("", Diag("nothing may be downloaded from a config dir that is not root-only"));
        R("release_conf_service_owned_rc").ShouldBe("66", Diag("a config dir owned by the service user must be refused"));
        R("release_conf_service_owned_url").ShouldBe("", Diag("nothing may be downloaded from a service-owned config dir"));

        // write_status(): status file lands without needing any sudo rule.
        R("status_written").ShouldBe("1", Diag("write_status must write last-upgrade.json as the service user (plain mv first)"));
        R("status_owner").ShouldBe("squid-tentacle", Diag("last-upgrade.json must stay owned by the service user"));

        // Legacy layout (older server): must still install under this sudo (CORE+LEGACY, or CORE alone on sudo-rs).
        R("legacy_layout_rc").ShouldBe("0", Diag("the legacy layout must install on every sudo"));
        R("legacy_layout_installed").ShouldBe("1", Diag("legacy layout must pass visudo (core+legacy, or core on sudo-rs)"));
        R("legacy_layout_scope_rule").ShouldNotBe("0", Diag("the legacy layout grants the systemd-run scope rule an older server's upgrade script needs"));
        R("legacy_layout_helper_installed").ShouldBe("1", Diag("the legacy layout still installs the standalone helper its sudoers grants (older servers use it)"));

        // Control: the legacy layout DOES grant what the frozen old blocks ask for, so they install there. This is what proves the
        // old_* denials above are real denials by the helper layout and not a broken block.
        R("legacy_layout_old_apt").ShouldBe("1", Diag("control: the frozen old apt block must install under the layout that grants the standalone helper"));
        R("legacy_layout_old_yum").ShouldBe("1", Diag("control: the frozen old dnf block must install under the layout that grants the standalone helper"));

        ctx.MarkClean();
    }

    private static bool DockerAvailable()
    {
        var (exitCode, _) = Exec("docker", ["version", "--format", "{{.Server.Version}}"], TimeSpan.FromSeconds(30));

        if (exitCode == 0) return true;

        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            throw new InvalidOperationException("Docker is required for the sudoers seam test on CI but 'docker version' failed — check the runner image.");

        return false;
    }

    private static (int ExitCode, string Output) Exec(string file, IEnumerable<string> args, TimeSpan timeout, string stdin = null)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin != null, UseShellExecute = false };

        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var p = Process.Start(psi)!;

            if (stdin != null)
            {
                p.StandardInput.Write(stdin);
                p.StandardInput.Close();
            }

            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                return (-1, $"timed out after {timeout}: {file} {string.Join(' ', args)}");
            }

            return (p.ExitCode, stdout.Result + stderr.Result);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private sealed class SeamContext : IDisposable
    {
        private readonly string _hostName;
        private readonly string _workDir = Path.Combine(Path.GetTempPath(), $"squid-sudoers-seam-{Guid.NewGuid():N}");
        private readonly string _containerName = $"squid-sudoers-seam-{Guid.NewGuid():N}";
        private bool _clean;

        public SeamContext(string hostName) { _hostName = hostName; }

        public (string Output, Dictionary<string, string> Results) Run(SudoHost host)
        {
            var image = BuildImage(host);

            StageInputs();

            var (exitCode, output) = Exec("docker", ["run", "--rm", "--name", _containerName, "-v", $"{_workDir}:/seam-in:ro", image, "bash", "/seam-in/sudoers-seam.sh", host.Flavour], TimeSpan.FromMinutes(5));

            output.ShouldContain("SEAM_DONE", customMessage: $"[{_hostName}] seam script did not finish (docker exit {exitCode}). Output:\n{output}");

            var results = output.Split('\n').Where(l => l.StartsWith("RESULT ", StringComparison.Ordinal)).Select(l => l["RESULT ".Length..].TrimEnd('\r')).Select(l => l.Split('=', 2)).GroupBy(kv => kv[0]).ToDictionary(g => g.Key, g => g.Last()[1]);

            return (output, results);
        }

        private string BuildImage(SudoHost host)
        {
            var tag = $"squid-sudoers-seam:{_hostName}";
            var dockerfile = $"FROM {host.BaseImage}\nRUN {host.Prepare}\n";

            var (exitCode, output) = Exec("docker", ["build", "-q", "-t", tag, "-"], TimeSpan.FromMinutes(10), dockerfile);

            exitCode.ShouldBe(0, customMessage: $"[{_hostName}] could not build the sudo test image from {host.BaseImage} (needs network to the distro mirror). Reproduce: printf '{dockerfile.Replace("\n", "\\n")}' | docker build -t {tag} -\n{output}");

            return tag;
        }

        private void StageInputs()
        {
            Directory.CreateDirectory(_workDir);

            var repoRoot = LocateRepoRoot();

            File.Copy(Path.Combine(repoRoot, "deploy", "scripts", "install-tentacle.sh"), Path.Combine(_workDir, "install-tentacle.sh"));
            File.Copy(Path.Combine(repoRoot, "src", "Squid.Core", "Resources", "Upgrade", "upgrade-linux-tentacle.sh"), Path.Combine(_workDir, "upgrade-linux-tentacle.sh"));
            File.Copy(Path.Combine(repoRoot, "tests", "Squid.LinuxTentacleE2ETests", "Infrastructure", "sudoers-seam.sh"), Path.Combine(_workDir, "sudoers-seam.sh"));
            File.Copy(Path.Combine(repoRoot, "tests", "Squid.LinuxTentacleE2ETests", "Infrastructure", "old-server-apt-install.sh"), Path.Combine(_workDir, "old-server-apt-install.sh"));
            File.Copy(Path.Combine(repoRoot, "tests", "Squid.LinuxTentacleE2ETests", "Infrastructure", "old-server-yum-install.sh"), Path.Combine(_workDir, "old-server-yum-install.sh"));
            File.WriteAllText(Path.Combine(_workDir, "apt-snippet.sh"), new AptUpgradeMethod().RenderDetectAndInstall(TargetVersion));
            File.WriteAllText(Path.Combine(_workDir, "yum-snippet.sh"), new YumUpgradeMethod().RenderDetectAndInstall(TargetVersion));
        }

        private static string LocateRepoRoot()
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            while (dir != null && !File.Exists(Path.Combine(dir, "deploy", "scripts", "install-tentacle.sh"))) dir = Path.GetDirectoryName(dir);

            return dir ?? throw new FileNotFoundException("Could not locate the repo root (deploy/scripts/install-tentacle.sh) above the test assembly.");
        }

        public void MarkClean() => _clean = true;

        public void Dispose()
        {
            if (!_clean) Exec("docker", ["rm", "-f", _containerName], TimeSpan.FromSeconds(30));

            try { if (Directory.Exists(_workDir)) Directory.Delete(_workDir, recursive: true); }
            catch { /* best-effort */ }
        }
    }
}
