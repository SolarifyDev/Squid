using System.Diagnostics;
using Squid.Tentacle.Flavors.KubernetesAgent;
using Squid.Tentacle.ScriptExecution;

namespace Squid.Tentacle.Tests.ScriptExecution;

public class DiskSpaceReadinessProbeTests
{
    [Fact]
    public void IsReady_CheckPasses_ReturnsTrue()
    {
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromSeconds(5), _ => true);

        probe.IsReady().ShouldBeTrue();
    }

    [Fact]
    public void IsReady_CheckFails_ReturnsFalse()
    {
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromSeconds(5), _ => false);

        probe.IsReady().ShouldBeFalse();
    }

    [Fact]
    public void IsReady_CheckThrows_ReturnsFalseInsteadOfThrowing()
    {
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromSeconds(5), _ => throw new IOException("boom"));

        probe.IsReady().ShouldBeFalse();
    }

    [Fact]
    public void IsReady_HungCheck_ReturnsNotReadyWithinTheTimeout_InsteadOfHanging()
    {
        using var release = new ManualResetEventSlim(false);
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromMilliseconds(200), _ => { release.Wait(); return true; });

        try
        {
            var started = DateTime.UtcNow;

            probe.IsReady().ShouldBeFalse();

            (DateTime.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void IsReady_WhileAPreviousCheckIsStillStuck_DoesNotStartAnotherThreadPerProbe()
    {
        using var release = new ManualResetEventSlim(false);
        var started = 0;
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromMilliseconds(100), _ => { Interlocked.Increment(ref started); release.Wait(); return true; });

        try
        {
            probe.IsReady().ShouldBeFalse();

            // On a busy machine the check gets its pool thread later than the 100 ms the probe waits for it.
            SpinWait.SpinUntil(() => Volatile.Read(ref started) == 1, TimeSpan.FromSeconds(30)).ShouldBeTrue("the check never began: no free pool thread within 30 s");

            for (var i = 0; i < 9; i++) probe.IsReady().ShouldBeFalse();

            started.ShouldBe(1, "a hung hard-mounted volume must strand ONE thread, not one per probe");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task IsReady_OverlappingProbesDuringAHealthyInFlightCheck_ShareItsResult_InsteadOfReportingNotReady()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromSeconds(10), _ => { Interlocked.Increment(ref calls); release.Wait(); return true; });

        var first = Task.Run(probe.IsReady);

        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5)).ShouldBeTrue("the first check must be in flight");

        // Dedicated threads, and only released once every one of them is running: a pool-queued probe that starts after the release would
        // legitimately begin a second check, which is not the overlap under test.
        var overlapping = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(probe.IsReady, TaskCreationOptions.LongRunning)).ToArray();

        SpinWait.SpinUntil(() => overlapping.All(t => t.Status == TaskStatus.Running), TimeSpan.FromSeconds(5)).ShouldBeTrue("every overlapping probe must be running before the check is released");

        await Task.Delay(200);
        release.Set();

        (await first.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();

        foreach (var probeResult in overlapping)
            (await probeResult.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue("a healthy check that is merely still running must not flap readiness for the other probes");

        calls.ShouldBe(1, "overlapping probes share the one in-flight check");
    }

    [Fact]
    public async Task IsReady_AJoinerWaitsOnlyForTheRemainingBudgetOfTheInFlightCheck_NotAFullTimeoutOfItsOwn()
    {
        var timeout = TimeSpan.FromSeconds(3);
        using var checking = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var probe = new DiskSpaceReadinessProbe("/ws", timeout, _ => { checking.Set(); release.Wait(); return true; });

        try
        {
            var first = Task.Run(probe.IsReady);

            checking.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            await Task.Delay(TimeSpan.FromSeconds(2.5));

            var joined = Stopwatch.StartNew();

            probe.IsReady().ShouldBeFalse();

            joined.Elapsed.ShouldBeLessThan(timeout, "the check has already used most of its budget; a joiner that waits a full timeout of its own waits at least this long");
            (await first.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeFalse();
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void IsReady_RecoversOnceTheStuckCheckCompletes()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var probe = new DiskSpaceReadinessProbe("/ws", TimeSpan.FromMilliseconds(100), _ =>
        {
            if (Interlocked.Increment(ref calls) == 1) release.Wait();

            return true;
        });

        probe.IsReady().ShouldBeFalse();

        release.Set();
        SpinWait.SpinUntil(() => probe.IsReady(), TimeSpan.FromSeconds(5)).ShouldBeTrue("the probe must report ready again after the volume recovers");
    }

    [Fact]
    public void AddWorkspaceReadinessChecks_NfsVerdictRunsBeforeTheDiskCheck_SoAnUnhealthyMountIsNeverStatfd()
    {
        var diskCalls = 0;
        var checks = new List<Func<bool>>();

        KubernetesAgentFlavor.AddWorkspaceReadinessChecks(checks, () => false, () => { diskCalls++; return true; });

        checks.All(check => check()).ShouldBeFalse();
        diskCalls.ShouldBe(0, "the disk statfs must not run when the NFS watchdog already reports unhealthy");
    }

    [Fact]
    public void AddWorkspaceReadinessChecks_WithoutInProcessWatchdog_StillChecksDisk()
    {
        var diskCalls = 0;
        var checks = new List<Func<bool>>();

        KubernetesAgentFlavor.AddWorkspaceReadinessChecks(checks, null, () => { diskCalls++; return true; });

        checks.All(check => check()).ShouldBeTrue();
        diskCalls.ShouldBe(1);
    }

    [Fact]
    public void KubernetesAgentFlavor_WiresReadinessThroughTheTimeoutProbe_NotTheBlockingCheck()
    {
        // Wiring guard: deleting the call site must fail a test (readiness on a hung NFS is the bug).
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Squid.Tentacle", "Flavors", "KubernetesAgent", "KubernetesAgentFlavor.cs"));

        source.ShouldContain("new DiskSpaceReadinessProbe(");
        source.ShouldContain("AddWorkspaceReadinessChecks(readinessChecks, nfsHealthy, diskProbe.IsReady)");
        source.ShouldNotContain("DiskSpaceChecker.HasSufficientSpace(");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, ".git")) && !File.Exists(Path.Combine(dir.FullName, ".git")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate .git — test must run inside the Squid repo working tree");
    }
}
