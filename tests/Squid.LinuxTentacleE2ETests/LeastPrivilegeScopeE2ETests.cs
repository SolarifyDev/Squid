using System.Diagnostics;
using System.Reflection;
using Xunit.Abstractions;

namespace Squid.LinuxTentacleE2ETests;

/// <summary>
/// Real systemd + real sudo proof of the one assumption the least-privilege upgrade layout rests on:
/// <c>upgrade-priv scope-run</c> detaches a script into a transient scope that runs AS THE CALLER (the
/// unprivileged service user), never as root, while a plain <c>sudo systemd-run</c> is refused.
///
/// <para>The production <c>upgrade-priv</c> helper text is installed root-owned under a unique path, granted
/// to a throwaway system user by a bare-path sudoers file, and driven exactly as the upgrade script drives it
/// (<c>sudo -n helper scope-run UNIT /tmp/squid-upgrade-scoped-PID-TS.sh</c>) through nested sudo from that user.
/// Unit tests prove the argv; only a real systemd can prove <c>systemd-run --scope --uid/--gid</c> really drops
/// privileges.</para>
///
/// <para>Tier: 🟢 High (Rule 12.4) — real helper bytes, real systemd-run, real sudo/visudo, real OS user.
/// Needs a passwordless-sudo Linux host with systemd (the GitHub <c>ubuntu-latest</c> runner); skipped elsewhere.</para>
/// </summary>
[Trait("Category", LinuxTentacleE2ECategories.SudoersCompat)]
public sealed class LeastPrivilegeScopeE2ETests
{
    private readonly ITestOutputHelper _out;

    public LeastPrivilegeScopeE2ETests(ITestOutputHelper output) { _out = output; }

    [Fact]
    public void ScopeRun_RunsTheCallersScriptAsTheCaller_AndPlainSystemdRunIsRefused()
    {
        if (!HostIsUsable()) return;

        using var ctx = new Context();

        ctx.Setup(_out);

        // Producer → consumer: the call the upgrade script makes, from the service user, through real sudo.
        var scope = ctx.AsUser($"sudo -n {ctx.Helper} scope-run squid-upgrade-e2e-{ctx.Id} {ctx.ScopedScript}");
        _out.WriteLine($"scope-run: exit {scope.ExitCode}\n{scope.Output}");

        scope.ExitCode.ShouldBe(0, $"scope-run must succeed for the caller's own scoped script. If it fails on 'systemd-run --uid': this systemd cannot drop privileges for a scope.\n{scope.Output}");

        var recorded = ctx.WaitForMarker();

        recorded.ShouldBe(ctx.UserUid, "the scoped script must run as the service user's uid. Root here means the scope is a root shell for any deployment script.");
        recorded.ShouldNotBe("0");

        // gid AND every supplementary group, as the scoped script itself sees them (`id -g`, `id -G`). systemd-run --uid/--gid keeps the
        // caller's groups on systemd 239-252 (RHEL 8/9, Ubuntu 20.04/22.04, Debian 12): a leaked gid 0 reads /etc/sudoers and friends.
        var gid = ctx.WaitForFile(ctx.GidMarker);
        var groups = ctx.WaitForFile(ctx.GroupsMarker);

        gid.ShouldBe(ctx.UserGid, "the scope must run with the service user's primary group");
        gid.ShouldNotBe("0");
        groups.Split(' ', StringSplitOptions.RemoveEmptyEntries).ShouldNotContain("0", $"the scope kept root's supplementary group: `id -G` printed '{groups}'");
        groups.ShouldBe(ctx.UserGid, $"the scope must hold no supplementary group, only the primary gid; `id -G` printed '{groups}'");

        // What that means in practice: a root-group-only file is NOT readable from the scope (the real consequence of a leaked gid 0).
        ctx.RootGroupSecretReadable().ShouldBeFalse("the scoped script read a file only root's group may read");

        // The old escalation: a generic scope as root. Must be denied by the real sudo, and run nothing.
        File.Delete(ctx.Marker2);
        var escalation = ctx.AsUser($"sudo -n /usr/bin/systemd-run --scope --collect --quiet /bin/sh -c 'id -u > {ctx.Marker2}'");

        escalation.ExitCode.ShouldNotBe(0, $"sudo systemd-run must NOT be grantable to the service user.\n{escalation.Output}");
        File.Exists(ctx.Marker2).ShouldBeFalse("nothing may have run as root");

        // The helper refuses hostile arguments under real sudo too.
        ctx.AsUser($"sudo -n {ctx.Helper} service restart sshd").ExitCode.ShouldBe(65);
        ctx.AsUser($"sudo -n {ctx.Helper} scope-run squid-upgrade-x /etc/passwd").ExitCode.ShouldBe(65);

        ctx.MarkClean();
    }

    private static bool HostIsUsable()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/run/systemd/system")) return false;

        return Exec("sudo", "-n", "true").ExitCode == 0;
    }

    private static (int ExitCode, string Output) Exec(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();

        if (!p.WaitForExit(TimeSpan.FromSeconds(90)))
        {
            try { p.Kill(true); } catch { /* best-effort */ }
            return (-1, $"timed out: {file} {string.Join(' ', args)}");
        }

        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private sealed class Context : IDisposable
    {
        private bool _clean;

        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
        public string User => $"sqdpriv{Id}";
        public string HelperDir => $"/usr/libexec/squid-e2e-{Id}";
        public string Helper => $"{HelperDir}/upgrade-priv";
        public string SudoersFile => $"/etc/sudoers.d/squid-e2e-{Id}";
        public string Marker => $"/tmp/squid-e2e-scope-{Id}.uid";
        public string Marker2 => $"/tmp/squid-e2e-escalation-{Id}.uid";
        public string GidMarker => $"/tmp/squid-e2e-scope-{Id}.gid";
        public string GroupsMarker => $"/tmp/squid-e2e-scope-{Id}.groups";
        public string SecretFile => $"/tmp/squid-e2e-rootgroup-{Id}.secret";
        public string SecretProbeMarker => $"/tmp/squid-e2e-secretprobe-{Id}.result";
        public string UserGid { get; private set; } = "";
        public string ScopedScript => $"/tmp/squid-upgrade-scoped-{Environment.ProcessId}-{Id}.sh";
        public string UserUid { get; private set; } = "";

        public void Setup(ITestOutputHelper output)
        {
            Run("useradd", "-r", "-M", "-s", "/usr/sbin/nologin", User);
            UserUid = Run("id", "-u", User).Output.Trim();
            UserGid = Run("id", "-g", User).Output.Trim();

            var helperText = File.ReadAllText(LocateResource("squid-tentacle-upgrade-priv.sh"));
            var staged = Path.Combine(Path.GetTempPath(), $"squid-e2e-priv-{Id}");
            File.WriteAllText(staged, helperText);

            Run("install", "-d", "-o", "root", "-g", "root", "-m", "0755", HelperDir);
            Run("install", "-o", "root", "-g", "root", "-m", "0755", staged, Helper);
            File.Delete(staged);

            var sudoersStaged = Path.Combine(Path.GetTempPath(), $"squid-e2e-sudoers-{Id}");
            File.WriteAllText(sudoersStaged, $"{User} ALL=(root) NOPASSWD: {Helper}\n");
            Run("chmod", "0440", sudoersStaged);

            var visudo = Run("visudo", "-c", "-f", sudoersStaged);
            output.WriteLine($"visudo: {visudo.ExitCode} {visudo.Output}");
            visudo.ExitCode.ShouldBe(0, visudo.Output);

            Run("install", "-o", "root", "-g", "root", "-m", "0440", sudoersStaged, SudoersFile);
            File.Delete(sudoersStaged);

            // The service user's own scoped script (what Phase A writes as the service user).
            // A file only root's group (gid 0) can read, probed from inside the scope: the leaked-group consequence, not just its id output.
            File.WriteAllText(SecretFile, "root-group-only");
            Run("chown", "root:root", SecretFile);
            Run("chmod", "0640", SecretFile);

            File.WriteAllText(ScopedScript, $"#!/bin/bash\nid -u > {Marker}\nid -g > {GidMarker}\nid -G > {GroupsMarker}\nif cat {SecretFile} >/dev/null 2>&1; then echo readable > {SecretProbeMarker}; else echo denied > {SecretProbeMarker}; fi\n");
            Run("chown", $"{User}:{User}", ScopedScript);
            Run("chmod", "0755", ScopedScript);
            foreach (var marker in new[] { Marker, GidMarker, GroupsMarker, SecretProbeMarker })
            {
                File.WriteAllText(marker, "");
                Run("chmod", "0666", marker);
            }
        }

        public (int ExitCode, string Output) AsUser(string command) => Exec("sudo", "-n", "-u", User, "-H", "bash", "-c", command);

        public string WaitForMarker() => WaitForFile(Marker);

        public bool RootGroupSecretReadable() => WaitForFile(SecretProbeMarker) == "readable";

        public string WaitForFile(string path)
        {
            for (var i = 0; i < 60; i++)
            {
                var text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";

                if (text.Length > 0) return text;

                Thread.Sleep(500);
            }

            return "<scope never wrote its marker within 30s; check `journalctl -u squid-upgrade-e2e-*`>";
        }

        public void MarkClean() => _clean = true;

        public void Dispose()
        {
            _ = _clean;

            foreach (var path in new[] { SudoersFile, Helper, ScopedScript, Marker, Marker2, GidMarker, GroupsMarker, SecretFile, SecretProbeMarker }) Exec("sudo", "-n", "rm", "-f", path);

            Exec("sudo", "-n", "rmdir", HelperDir);
            Exec("sudo", "-n", "userdel", User);
        }

        private static (int ExitCode, string Output) Run(string file, params string[] args)
        {
            var r = Exec("sudo", ["-n", file, .. args]);
            r.ExitCode.ShouldBe(0, $"setup step failed: sudo {file} {string.Join(' ', args)}\n{r.Output}");

            return r;
        }

        private static string LocateResource(string name)
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            while (dir != null && !File.Exists(Path.Combine(dir, "deploy", "scripts", "install-tentacle.sh"))) dir = Path.GetDirectoryName(dir);

            return Path.Combine(dir ?? throw new FileNotFoundException("repo root not found"), "src", "Squid.Core", "Resources", "Upgrade", name);
        }
    }
}
