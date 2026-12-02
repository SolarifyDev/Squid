using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Squid.Tentacle.ServiceHost;
using Squid.WindowsTentacleE2ETests.Infrastructure;

namespace Squid.WindowsTentacleE2ETests;

/// <summary>
/// E2E pin for the SCM auto-restart-on-failure contract — the operator-facing promise
/// that an unexpectedly-killed Tentacle service comes back on its own without
/// intervention. Sibling to <see cref="WindowsServiceHostE2ETests"/>'s
/// <c>Install_AppliesRestartOnFailurePolicy</c>, which only confirmed
/// <c>sc qfailure</c> shows the RESTART policy registered.
///
/// <para><b>Production gap closed</b>: registering the failure-actions policy is
/// necessary but not sufficient. The policy can be present yet not engage in practice
/// for several reasons:
/// <list type="bullet">
///   <item>Service exits with code 0 (graceful) — policy doesn't apply (this is by
///         design but operators frequently misclassify their own failure modes)</item>
///   <item>SCM's "reset failure count" period is misconfigured — restart attempts
///         deplete after a few hours of intermittent failures</item>
///   <item>Service is part of a cluster, SCM's "Run program" action runs first and
///         overrides RESTART</item>
///   <item>Service-host process has a parent watchdog that's also dying — SCM sees
///         the parent fail and the child gets reaped, never restarted</item>
/// </list>
///
/// Only an actual kill+wait test surfaces a regression in any of those. Without this
/// invariant, a Tentacle that crashes once stays dead until manual operator
/// intervention — defeats the unattended-fleet operating model.</para>
///
/// <para><b>Method</b>: install a real Windows service via
/// <see cref="WindowsServiceHost"/>, capture the running PID, force-kill via
/// <see cref="Process.Kill(bool)"/> (which translates to <c>TerminateProcess</c> —
/// SCM treats this as an unexpected failure), then poll <c>sc queryex</c> for
/// RUNNING with a fresh PID within 30 seconds.</para>
///
/// <para><b>Tier</b>: 🟢 High-fidelity. Real <c>sc.exe</c>, real SCM database, real
/// ServiceBase host process spawned by SCM, real kernel-level TerminateProcess. Skip
/// guard via <see cref="WindowsServiceFixture.IsAvailable"/> keeps the suite green on
/// non-Windows / non-admin hosts.</para>
/// </summary>
[Trait("Category", WindowsUpgradeE2ECategories.ServiceHost)]
public class WindowsServiceHostAutoRestartE2ETests
{
    private const int Stopped = 1;
    private const int Running = 4;

    [Fact]
    public void ServiceCrashesUnexpectedly_ScmRestartsWithinThirtySeconds_NewPidProvesFreshProcess()
    {
        if (!WindowsServiceFixture.IsAvailable) return;

        using var ctx = new AutoRestartTestContext();
        var host = new WindowsServiceHost();

        // ──── STAGE 1: Install + start the service ────────────────────────────────
        host.Install(ctx.BuildInstallRequest()).ShouldBe(0,
            customMessage: $"Install failed for service '{ctx.ServiceName}'.");

        try
        {
            var pidBeforeKill = WaitForScState(ctx.ServiceName, Running, TimeSpan.FromSeconds(30));
            pidBeforeKill.ShouldNotBeNull($"Service '{ctx.ServiceName}' did not report RUNNING with a PID within 30s after install.");

            using var processToKill = Process.GetProcessById(pidBeforeKill.Value);
            // Retaining the original process handle prevents Windows from recycling its PID during the test.
            _ = processToKill.SafeHandle;
            var restartTimer = Stopwatch.StartNew();

            processToKill.Kill(entireProcessTree: true);
            processToKill.WaitForExit(TimeSpan.FromSeconds(10)).ShouldBeTrue(
                $"The original service process (PID {pidBeforeKill}) did not exit within 10s.");

            WaitForScState(ctx.ServiceName, Stopped, TimeSpan.FromSeconds(10)).ShouldNotBeNull(
                $"SCM did not report service '{ctx.ServiceName}' as STOPPED after terminating PID {pidBeforeKill}.");

            var pidAfterRestart = WaitForScState(
                ctx.ServiceName, Running, TimeSpan.FromSeconds(30) - restartTimer.Elapsed, pidBeforeKill);

            pidAfterRestart.ShouldNotBeNull(
                $"SCM did not report service '{ctx.ServiceName}' RUNNING with a fresh PID within 30s after terminating PID {pidBeforeKill}. " +
                $"Check the recovery settings with sc qfailure {ctx.ServiceName} and the Windows Application and System logs.");
        }
        finally
        {
            ctx.UninstallBestEffort(host);
        }
    }

    // ── Helpers (mirror WindowsServiceHostE2ETests private helpers; duplicated for class isolation) ──

    private sealed class AutoRestartTestContext : IDisposable
    {
        public string ServiceName { get; }
        public string InstallDir { get; }
        public string BinaryPath => Path.Combine(InstallDir, "SquidUpgradeE2ETestService.exe");

        private bool _uninstalled;

        public AutoRestartTestContext()
        {
            ServiceName = $"SquidAutoRestartE2E_{Guid.NewGuid():N}";
            InstallDir = Path.Combine(Path.GetTempPath(), $"squid-auto-restart-e2e-{Guid.NewGuid():N}");
            StageBinaryTree();
        }

        public ServiceInstallRequest BuildInstallRequest() => new()
        {
            ServiceName = ServiceName,
            Description = $"WindowsServiceHostAutoRestartE2E ({ServiceName})",
            ExecStart = BinaryPath,
            WorkingDirectory = InstallDir,
            ExecArgs = ["--service"]
        };

        public void MarkUninstalled() => _uninstalled = true;

        public void UninstallBestEffort(WindowsServiceHost host)
        {
            if (_uninstalled) return;

            try
            {
                host.Uninstall(ServiceName);
                _uninstalled = true;
            }
            catch
            {
                // Best-effort. Dispose's RunSc fallback will retry.
            }
        }

        public void Dispose()
        {
            if (!_uninstalled)
            {
                // Last-ditch direct-sc.exe cleanup so the test process doesn't leave
                // orphan services in the SCM database.
                try { RunSc("stop", ServiceName); } catch { /* best-effort */ }
                try { RunSc("delete", ServiceName); } catch { /* best-effort */ }
            }

            try
            {
                if (Directory.Exists(InstallDir))
                    Directory.Delete(InstallDir, recursive: true);
            }
            catch { /* best-effort */ }
        }

        private void StageBinaryTree()
        {
            var sourceExe = LocateTestServiceExe();
            var sourceDir = Path.GetDirectoryName(sourceExe)!;

            Directory.CreateDirectory(InstallDir);

            foreach (var sourceFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(sourceDir, sourceFile);
                var destFile = Path.Combine(InstallDir, relativePath);
                var destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                File.Copy(sourceFile, destFile, overwrite: true);
            }

            File.WriteAllText(Path.Combine(InstallDir, "version.txt"), "AutoRestartE2E-1.0.0");
        }
    }

    private static string LocateTestServiceExe()
    {
        var thisAssemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var configDir = Path.GetDirectoryName(thisAssemblyDir)!;
        var binDir = Path.GetDirectoryName(configDir)!;
        var testProjectDir = Path.GetDirectoryName(binDir)!;
        var testsDir = Path.GetDirectoryName(testProjectDir)!;
        var configName = Path.GetFileName(configDir);
        var tfmName = Path.GetFileName(thisAssemblyDir);

        var candidate = Path.Combine(
            testsDir, "Squid.WindowsTentacleE2E.TestService", "bin", configName, tfmName,
            "SquidUpgradeE2ETestService.exe");

        if (!File.Exists(candidate))
            throw new FileNotFoundException(
                $"test-service exe not found at expected location: {candidate}. " +
                "Project reference Squid.WindowsTentacleE2ETests → Squid.WindowsTentacleE2E.TestService should cascade-build it.");

        return candidate;
    }

    private static int? WaitForScState(string serviceName, int expectedState, TimeSpan timeout, int? previousPid = null)
    {
        var timer = Stopwatch.StartNew();

        while (timer.Elapsed < timeout)
        {
            var (exitCode, stdout, _) = RunSc("queryex", serviceName);
            var stateMatch = Regex.Match(stdout, @"(?m)^[ \t]*STATE[ \t]*:[ \t]*(\d+)\b");

            if (exitCode == 0 && int.TryParse(stateMatch.Groups[1].Value, out var state) && state == expectedState)
            {
                if (state == Stopped) return 0;

                var pidMatch = Regex.Match(stdout, @"(?m)^[ \t]*PID[ \t]*:[ \t]*(\d+)\b");
                if (int.TryParse(pidMatch.Groups[1].Value, out var pid) && pid > 0 && pid != previousPid)
                    return pid;
            }

            Thread.Sleep(500);
        }

        return null;
    }

    private static (int exitCode, string stdout, string stderr) RunSc(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "sc.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(TimeSpan.FromSeconds(15)))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            return (int.MinValue, "(sc.exe hung beyond 15s, killed)", string.Empty);
        }

        return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
    }
}
