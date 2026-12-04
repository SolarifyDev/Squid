using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Settings.Scripts;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The switch to the unprivileged account is made only when it is safe, and otherwise scripts run exactly as before. The decision is pure and tested with the system's
/// facts passed in; what needs root and a container (the real switch) is asserted inside the built image by deploy/docker/squid/e2e-test.sh.
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class ScriptRunnerUserTests
{
    private const string Passwd = "root:x:0:0:root:/root:/bin/bash\nsquid-runner:x:990:990::/home/squid-runner:/usr/sbin/nologin\npostgres:x:999:999::/var/lib/postgresql:/bin/bash\n";

    private static readonly RunnerIdentity Identity = new("squid-runner", 990, 990, "/home/squid-runner");

    // === The decision ===

    [Fact]
    public void Decide_RootOnLinux_AccountExists_ProbeOk_SwitchesAndIsQuiet()
    {
        var decision = ScriptRunnerUser.Decide(true, true, Passwd, _ => null);

        decision.Identity.ShouldBe(Identity);
        decision.Warn.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Decide_NotLinux_OrNotRoot_NeverSwitches_AndDoesNotProbe(bool linux, bool root)
    {
        var probed = false;

        var decision = ScriptRunnerUser.Decide(linux, root, Passwd, _ => { probed = true; return null; });

        decision.Identity.ShouldBeNull();
        decision.Warn.ShouldBeFalse("a dev machine or a non-root container has nothing to warn about");
        probed.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("root:x:0:0:root:/root:/bin/bash\n")]
    [InlineData("squid-runner:x:0:0::/root:/bin/sh\n")]
    [InlineData("squid-runner:x:notanumber:990::/home/x:/bin/sh\n")]
    [InlineData("squid-runner:x:990\n")]
    public void Decide_RootButNoUsableAccount_FallsBack_WithAWarning_AndDoesNotProbe(string passwd)
    {
        var probed = false;

        var decision = ScriptRunnerUser.Decide(true, true, passwd, _ => { probed = true; return null; });

        decision.Identity.ShouldBeNull();
        decision.Warn.ShouldBeTrue();
        decision.Reason.ShouldContain("squid-runner");
        probed.ShouldBeFalse();
    }

    [Fact]
    public void Decide_ProbeFails_FallsBack_WithAWarningThatSaysWhy()
    {
        var decision = ScriptRunnerUser.Decide(true, true, Passwd, _ => "cannot enter /root/.dotnet/tools on PATH");

        decision.Identity.ShouldBeNull();
        decision.Warn.ShouldBeTrue();
        decision.Reason.ShouldContain("cannot enter /root/.dotnet/tools on PATH");
    }

    [Fact]
    public void Decide_OnlyAFailedProbe_IsWorthRetrying()
    {
        ScriptRunnerUser.Decide(true, true, Passwd, _ => "slow").Retry.ShouldBeTrue();
        ScriptRunnerUser.Decide(true, true, Passwd, _ => null).Retry.ShouldBeFalse();
        ScriptRunnerUser.Decide(true, true, "", _ => null).Retry.ShouldBeFalse();
        ScriptRunnerUser.Decide(true, false, Passwd, _ => null).Retry.ShouldBeFalse();
        ScriptRunnerUser.Decide(false, true, Passwd, _ => null).Retry.ShouldBeFalse();
    }

    // === A failed probe must not switch isolation off until restart ===

    private static ScriptRunnerUser.DecisionCache Cache(Func<ScriptRunnerUser.Decision> decide, Func<DateTime> now) => new(decide, now, TimeSpan.FromMinutes(1));

    [Fact]
    public void Cache_DecidesOnce_ForASuccessOrAStaticFallback()
    {
        var calls = 0;
        var now = DateTime.UtcNow;

        var active = Cache(() => { calls++; return new ScriptRunnerUser.Decision(Identity, "on", false); }, () => now);

        active.Get().ShouldBe(Identity);
        now = now.AddDays(1);
        active.Get().ShouldBe(Identity);
        calls.ShouldBe(1);

        var missing = Cache(() => { calls++; return new ScriptRunnerUser.Decision(null, "no account", true); }, () => now);

        missing.Get().ShouldBeNull();
        now = now.AddDays(1);
        missing.Get().ShouldBeNull();
        calls.ShouldBe(2);
    }

    [Fact]
    public void Cache_FailedProbe_FallsBackNow_ThenIsRetried_AndIsolationComesBackOnceItPasses()
    {
        var calls = 0;
        var now = DateTime.UtcNow;
        var healthy = false;

        var cache = Cache(() => { calls++; return healthy ? new ScriptRunnerUser.Decision(Identity, "on", false) : new ScriptRunnerUser.Decision(null, "probe timed out", true, Retry: true); }, () => now);

        cache.Get().ShouldBeNull("a failed probe runs scripts as before: nothing that works today stops working");
        now = now.AddSeconds(30);
        cache.Get().ShouldBeNull();
        calls.ShouldBe(1);

        healthy = true;
        now = now.AddSeconds(31);

        cache.Get().ShouldBe(Identity);
        calls.ShouldBe(2);

        now = now.AddDays(1);
        cache.Get().ShouldBe(Identity);
        calls.ShouldBe(2);
    }

    [Fact]
    public void FindAccount_ReadsIdsAndHome_FromTheRightLine()
    {
        ScriptRunnerUser.FindAccount(Passwd, "squid-runner").ShouldBe(Identity);
        ScriptRunnerUser.FindAccount(Passwd, "postgres").ShouldBe(new RunnerIdentity("postgres", 999, 999, "/var/lib/postgresql"));
        ScriptRunnerUser.FindAccount(Passwd, "nobody").ShouldBeNull();
    }

    [Fact]
    public void UserName_IsPinned() => ScriptRunnerUser.UserName.ShouldBe("squid-runner");

    // === The image and the code name the same account ===

    [Fact]
    public void DockerfileApi_CreatesTheAccountTheCodeLooksFor_AndKeepsToolsOutOfRoot()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepoRoot(), "Dockerfile.Api"));

        dockerfile.ShouldContain($"useradd --system --uid 990 --gid 990 --create-home --home-dir /home/{ScriptRunnerUser.UserName}");
        dockerfile.ShouldContain("dotnet tool install --tool-path /opt/dotnet-tools dotnet-script");
        dockerfile.ShouldNotContain("/root/.dotnet/tools", Case.Sensitive, "the runner account cannot enter /root, so a tool there would stop working for it");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dockerfile.Api"))) dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Dockerfile.Api not found above the test output");
    }

    // === Files ===

    [Fact]
    public void Chown_WalksTheTree_AndSurvivesALinkOutOfIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "squid-chown-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "squid-chown-outside-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(root, "a", "b", "f.txt"), "x");
        File.WriteAllText(Path.Combine(outside, "o.txt"), "x");
        Directory.CreateSymbolicLink(Path.Combine(root, "link"), outside);

        try
        {
            var self = CurrentUser();

            Should.NotThrow(() => ScriptRunnerUser.Chown(root, self));
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void HardenConfigurationFiles_MakesAppsettingsOwnerOnly_AndLeavesOtherFilesAlone()
    {
        var dir = Path.Combine(Path.GetTempPath(), "squid-harden-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var plain = Write(dir, "appsettings.json", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var env = Write(dir, "appsettings.Production.json", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
            var other = Write(dir, "other.json", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

            ScriptRunnerUser.HardenConfigurationFiles(dir);

            File.GetUnixFileMode(plain).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(env).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(other).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // === Hardening follows the first decision that yields an identity, not only the startup one ===

    [Fact]
    public void ProductionCache_FirstProbeFails_ConfigStaysAsIs_ThenHardensWhenALaterProbeSucceeds()
    {
        var dir = Path.Combine(Path.GetTempPath(), "squid-harden-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var settings = Write(dir, "appsettings.json", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var now = DateTime.UtcNow;
            var healthy = false;

            var cache = ScriptRunnerUser.NewCache(() => healthy ? new ScriptRunnerUser.Decision(Identity, "on", false) : new ScriptRunnerUser.Decision(null, "probe timed out", true, Retry: true), () => now, dir);

            cache.Get().ShouldBeNull();
            File.GetUnixFileMode(settings).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, "no isolation yet: nothing is hardened, nothing that works today changes");

            healthy = true;
            now = now.AddSeconds(61);

            cache.Get().ShouldBe(Identity);
            File.GetUnixFileMode(settings).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite, "the late success must harden the configuration, or isolation is on with the secrets still readable");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ProductionCache_HardensOnTheFirstDecision_AndNeverForADecisionWithoutAnIdentity()
    {
        var dir = Path.Combine(Path.GetTempPath(), "squid-harden-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var settings = Write(dir, "appsettings.json", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

            ScriptRunnerUser.NewCache(() => new ScriptRunnerUser.Decision(null, "no account", true), () => DateTime.UtcNow, dir).Get().ShouldBeNull();
            File.GetUnixFileMode(settings).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

            ScriptRunnerUser.NewCache(() => new ScriptRunnerUser.Decision(Identity, "on", false), () => DateTime.UtcNow, dir).Get().ShouldBe(Identity);
            File.GetUnixFileMode(settings).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cache_RunsTheIdentityHookOnce_NotOnEveryGet()
    {
        var calls = 0;
        var cache = new ScriptRunnerUser.DecisionCache(() => new ScriptRunnerUser.Decision(Identity, "on", false), () => DateTime.UtcNow, TimeSpan.FromMinutes(1), _ => calls++);

        cache.Get();
        cache.Get();
        cache.Get();

        calls.ShouldBe(1);
    }

    [Fact]
    public void ProductionCache_ABrokenConfigurationDirectory_DoesNotBreakTheDecision()
    {
        var missing = Path.Combine(Path.GetTempPath(), "squid-harden-missing-" + Guid.NewGuid().ToString("N"));

        ScriptRunnerUser.NewCache(() => new ScriptRunnerUser.Decision(Identity, "on", false), () => DateTime.UtcNow, missing).Get().ShouldBe(Identity);
    }

    // Seam: the process-wide cache that LocalProcessRunner and the startup both read is the one with the hardening hook; a plain cache would pass every test above.
    [Fact]
    public void TheProcessWideCache_IsBuiltWithTheHardeningHook()
    {
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var cache = typeof(ScriptRunnerUser).GetField("Cache", flags)!.GetValue(null)!;
        var hook = cache.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single(f => f.FieldType == typeof(Action<RunnerIdentity>)).GetValue(cache);

        hook.ShouldNotBeNull();
    }

    private static string Write(string dir, string name, UnixFileMode mode)
    {
        var path = Path.Combine(dir, name);

        File.WriteAllText(path, "{}");
        File.SetUnixFileMode(path, mode);

        return path;
    }

    private static RunnerIdentity CurrentUser() => new(Environment.UserName, (uint)Id("-u"), (uint)Id("-g"), "/tmp");

    private static int Id(string flag)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("id", flag) { RedirectStandardOutput = true })!;
        var text = p.StandardOutput.ReadToEnd();

        p.WaitForExit();

        return int.Parse(text.Trim());
    }

    // === The runner applies the identity ===

    [Fact]
    public async Task Runner_WithoutAnAccount_RunsAsBefore_HomeUntouched()
    {
        var runner = new LocalProcessRunner(null, () => null);

        var result = await runner.RunAsync("bash", "-c \"echo home=$HOME\"", Path.GetTempPath(), CancellationToken.None);

        result.LogLines.ShouldContain($"home={Environment.GetEnvironmentVariable("HOME")}");
    }

    [Fact]
    public async Task Runner_WithAnAccount_StartsAsIt_WithItsHome_AndOwnsTheWorkDir()
    {
        var self = CurrentUser() with { Home = "/tmp/squid-fake-runner-home" };
        var runner = new LocalProcessRunner(null, () => self);
        var dir = Path.Combine(Path.GetTempPath(), "squid-seam-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var result = await runner.RunAsync("bash", "-c \"echo home=$HOME user=$USER logname=$LOGNAME\"", dir, CancellationToken.None);

            result.Success.ShouldBeTrue(string.Join('\n', result.LogLines));
            result.LogLines.ShouldContain($"home=/tmp/squid-fake-runner-home user={self.UserName} logname={self.UserName}");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Runner_WithAnAccount_ACallerHomeWins()
    {
        var self = CurrentUser() with { Home = "/tmp/squid-fake-runner-home" };
        var runner = new LocalProcessRunner(null, () => self);

        var dir = Path.Combine(Path.GetTempPath(), "squid-seam-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var result = await runner.RunAsync("bash", "-c \"echo home=$HOME\"", dir, CancellationToken.None, environmentVariables: new Dictionary<string, string> { ["HOME"] = "/caller" });

            result.LogLines.ShouldContain("home=/caller");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Runner_OptOutSetting_NeverAsksForTheAccount()
    {
        var asked = false;
        var runner = new LocalProcessRunner(new ScriptEnvironmentSetting { RunAsRunnerUser = false }, () => { asked = true; return Identity; });

        var result = await runner.RunAsync("bash", "-c \"echo ok\"", Path.GetTempPath(), CancellationToken.None);

        result.Success.ShouldBeTrue();
        asked.ShouldBeFalse();
    }

    [Fact]
    public void Setting_RunAsRunnerUser_DefaultsOn_AndBindsFromConfiguration()
    {
        new ScriptEnvironmentSetting().RunAsRunnerUser.ShouldBeTrue();
        new ScriptEnvironmentSetting(new ConfigurationBuilder().Build()).RunAsRunnerUser.ShouldBeTrue();

        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["ScriptEnvironment:RunAsRunnerUser"] = "false" }).Build();

        new ScriptEnvironmentSetting(off).RunAsRunnerUser.ShouldBeFalse();
    }

    // === The pod's service-account token ===
    // The probe script runs here as the current (unprivileged) user against files whose mode the test sets, so its real output feeds the real decision. Root reads
    // everything, so these skip when the tests run as root (the switch itself, as root, is covered by the image E2E).

    private static bool CanRunProbeUnprivileged => !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;

    private static (int ExitCode, string Output) RunProbe(string home, string token)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        foreach (var argument in new[] { "-c", ScriptRunnerUser.ProbeScript, "squid-runner-probe", token })
            psi.ArgumentList.Add(argument);

        psi.Environment["HOME"] = home;

        using var process = System.Diagnostics.Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd().Trim();

        process.WaitForExit(15000).ShouldBeTrue("the probe script did not finish within 15s");

        return (process.ExitCode, output);
    }

    private sealed class TokenMount : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"squid-probe-{Guid.NewGuid():N}");
        public string Home => Path.Combine(Root, "home");
        public string Directory_ => Path.Combine(Root, "serviceaccount");
        public string Token => Path.Combine(Directory_, "token");

        public TokenMount()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Directory_);
            File.WriteAllText(Token, "token-for-the-probe-test");
        }

        public void Dispose()
        {
            File.SetUnixFileMode(Directory_, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(Root, true);
        }
    }

    [Theory]
    [InlineData(false, false, 0)]   // token readable                       -> isolation can stay on
    [InlineData(true, false, 5)]    // token mode 000 (runAsUser/fsGroup)   -> refused, exit 5
    [InlineData(false, true, 5)]    // its directory cannot be entered     -> refused, exit 5
    public void ProbeScript_RefusesOnlyAnUnreadableToken(bool tokenUnreadable, bool directoryClosed, int expectedExit)
    {
        if (!CanRunProbeUnprivileged) return;

        using var mount = new TokenMount();

        if (tokenUnreadable) File.SetUnixFileMode(mount.Token, UnixFileMode.None);
        if (directoryClosed) File.SetUnixFileMode(mount.Directory_, UnixFileMode.UserWrite);

        var (exitCode, output) = RunProbe(mount.Home, mount.Token);

        exitCode.ShouldBe(expectedExit, customMessage: $"probe output: {output}");

        if (expectedExit == 0) return;

        output.ShouldBe($"{ScriptRunnerUser.PodTokenUnreadable} {mount.Token}", "the warning must name the file the account cannot read");
    }

    [Fact]
    public void ProbeScript_NoTokenMounted_PassesWithoutLookingForOne()
    {
        if (!CanRunProbeUnprivileged) return;

        using var mount = new TokenMount();

        RunProbe(mount.Home, string.Empty).ExitCode.ShouldBe(0);
    }

    [Fact]
    public void Decide_FedTheRealProbeOutputForAnUnreadableToken_FallsBackWithAWarning_AndDoesNotRetryEveryMinute()
    {
        if (!CanRunProbeUnprivileged) return;

        using var mount = new TokenMount();
        File.SetUnixFileMode(mount.Token, UnixFileMode.None);

        var (_, output) = RunProbe(mount.Home, mount.Token);
        var decision = ScriptRunnerUser.Decide(true, true, Passwd, _ => output);

        decision.Identity.ShouldBeNull();
        decision.Warn.ShouldBeTrue();
        decision.Retry.ShouldBeFalse("the pod's securityContext does not change while it runs, so a retry would only repeat the warning every minute");
        decision.Reason.ShouldContain(mount.Token);
    }

    [Fact]
    public void DescribeTokenAccess_NamesTheFile_ItsOwnership_TheAccount_AndEveryWayOut()
    {
        var ownership = "/var/run/secrets/kubernetes.io/serviceaccount: mode 1777, owner uid 0, group gid 2000; /var/run/secrets/kubernetes.io/serviceaccount/token: mode 640, owner uid 0, group gid 2000";
        var text = ScriptRunnerUser.DescribeTokenAccess(ScriptRunnerUser.PodServiceAccountToken, Identity, ownership);

        text.ShouldStartWith($"{ownership}; 'squid-runner' is uid 990, gid 990.");
        text.ShouldContain("runAsUser or fsGroup");
        text.ShouldContain("automountServiceAccountToken: false");

        ScriptRunnerUser.DescribeTokenAccess("/t", Identity, null).ShouldStartWith("/t: mode and owner unknown; 'squid-runner' is uid 990, gid 990.");
    }

    [Fact]
    public void PodServiceAccountToken_IsWhereTheKubectlContextScriptsReadIt() => ScriptRunnerUser.PodServiceAccountToken.ShouldBe("/var/run/secrets/kubernetes.io/serviceaccount/token");
}
