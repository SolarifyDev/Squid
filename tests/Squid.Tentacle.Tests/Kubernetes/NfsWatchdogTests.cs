using System;
using System.IO;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Health;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.Tests.Health;

namespace Squid.Tentacle.Tests.Kubernetes;

[Collection(TentacleMetricsCollection.Name)]
public class NfsWatchdogTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Mock<IKubernetesPodOperations> _podOps = new();
    private readonly KubernetesSettings _settings = new()
    {
        TentacleNamespace = "test-ns", TentaclePodName = "self", TentaclePodUid = "self-uid"
    };

    public NfsWatchdogTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"squid-nfs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        TentacleMetrics.Reset();
    }

    private NfsWatchdog CreateWatchdog(int forceKillThreshold = 3)
    {
        _settings.NfsWatchdogForceKillThreshold = forceKillThreshold;
        return new NfsWatchdog(_tempDir, _podOps.Object, _settings);
    }

    [Fact]
    public void IsHealthy_InitialState_ReturnsTrue()
    {
        var watchdog = CreateWatchdog();

        watchdog.IsHealthy.ShouldBeTrue();
    }

    [Fact]
    public void Name_ReturnsNfsWatchdog()
    {
        var watchdog = CreateWatchdog();

        watchdog.Name.ShouldBe("NfsWatchdog");
    }

    [Fact]
    public async Task RunAsync_CancelledImmediately_CompletesGracefully()
    {
        var watchdog = CreateWatchdog();
        var cts = new CancellationTokenSource();
        cts.Cancel();

        await watchdog.RunAsync(cts.Token);
    }

    [Fact]
    public async Task RunAsync_ValidWorkspace_RemainsHealthy()
    {
        var watchdog = CreateWatchdog();
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await watchdog.RunAsync(cts.Token);

        watchdog.IsHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_WorkspaceDeleted_BecomesUnhealthy()
    {
        var watchdog = CreateWatchdog();

        Directory.Delete(_tempDir, true);

        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await watchdog.RunAsync(cts.Token);

        watchdog.IsHealthy.ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_WorkspaceRecovered_BecomesHealthyAgain()
    {
        var watchdog = CreateWatchdog();

        Directory.Delete(_tempDir, true);
        var cts1 = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await watchdog.RunAsync(cts1.Token);
        watchdog.IsHealthy.ShouldBeFalse();

        Directory.CreateDirectory(_tempDir);
        var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await watchdog.RunAsync(cts2.Token);
        watchdog.IsHealthy.ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_CleansSentinelFile_NoLeftoverFiles()
    {
        var watchdog = CreateWatchdog();
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await watchdog.RunAsync(cts.Token);

        var sentinelPath = Path.Combine(_tempDir, ".squid-nfs-watchdog");
        File.Exists(sentinelPath).ShouldBeFalse();
    }

    // ========== Force-Kill Recovery ==========

    [Fact]
    public void SingleFailure_DoesNotDeletePod()
    {
        var watchdog = CreateWatchdog(forceKillThreshold: 3);

        Directory.Delete(_tempDir, true);
        watchdog.CheckWorkspaceHealth();

        watchdog.ConsecutiveFailures.ShouldBe(1);
        _podOps.Verify(o => o.DeletePod(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ConsecutiveFailuresBelowThreshold_DoesNotDeletePod()
    {
        var watchdog = CreateWatchdog(forceKillThreshold: 3);

        Directory.Delete(_tempDir, true);
        watchdog.CheckWorkspaceHealth();
        watchdog.CheckWorkspaceHealth();

        watchdog.ConsecutiveFailures.ShouldBe(2);
        _podOps.Verify(o => o.DeletePod(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ConsecutiveFailuresReachThreshold_DeletesPod()
    {
        var watchdog = CreateWatchdog(forceKillThreshold: 3);

        Directory.Delete(_tempDir, true);
        watchdog.CheckWorkspaceHealth();
        watchdog.CheckWorkspaceHealth();
        watchdog.CheckWorkspaceHealth();

        _podOps.Verify(o => o.DeletePod("self", "test-ns", It.IsAny<int?>(), "self-uid"), Times.Once);
    }

    [Fact]
    public void FailureThenRecovery_ResetsCounter()
    {
        var watchdog = CreateWatchdog(forceKillThreshold: 3);

        Directory.Delete(_tempDir, true);
        watchdog.CheckWorkspaceHealth();
        watchdog.CheckWorkspaceHealth();
        watchdog.ConsecutiveFailures.ShouldBe(2);

        Directory.CreateDirectory(_tempDir);
        watchdog.CheckWorkspaceHealth();
        watchdog.ConsecutiveFailures.ShouldBe(0);

        _podOps.Verify(o => o.DeletePod(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ForceKill_IncrementsMetric()
    {
        var watchdog = CreateWatchdog(forceKillThreshold: 1);

        Directory.Delete(_tempDir, true);
        watchdog.CheckWorkspaceHealth();

        TentacleMetrics.NfsForceKillsTotal.ShouldBe(1);
    }

    [Fact]
    public void ForceDeleteSelf_UsesConfiguredGracePeriod()
    {
        _settings.NfsForceKillGracePeriodSeconds = 45;
        var watchdog = CreateWatchdog(forceKillThreshold: 1);

        Directory.Delete(_tempDir, true);
        watchdog.CheckWorkspaceHealth();

        _podOps.Verify(o => o.DeletePod("self", "test-ns", 45, "self-uid"), Times.Once);
        _podOps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("", "self-uid")]
    [InlineData("self", "")]
    public void MissingPodIdentity_WhenFallbackAlsoUnavailable_DoesNotDeletePod(string name, string uid)
    {
        _settings.TentaclePodName = name;
        _settings.TentaclePodUid = uid;
        _settings.NfsWatchdogForceKillThreshold = 1;
        var watchdog = new NfsWatchdog(_tempDir, _podOps.Object, _settings, hostnameProvider: () => null);
        Directory.Delete(_tempDir, true);

        watchdog.CheckWorkspaceHealth();

        watchdog.IsHealthy.ShouldBeFalse();
        _podOps.Verify(o => o.DeletePod(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ForceDeleteSelf_WithoutDownwardApiEnvVars_FallsBackToHostnameAndReadPodStatusUid()
    {
        _settings.TentaclePodName = "";
        _settings.TentaclePodUid = "";
        _settings.NfsWatchdogForceKillThreshold = 1;
        _podOps.Setup(o => o.ReadPodStatus("agent-pod-from-hostname", "test-ns"))
            .Returns(new k8s.Models.V1Pod
            {
                Metadata = new k8s.Models.V1ObjectMeta { Name = "agent-pod-from-hostname", Uid = "resolved-uid-123" }
            });

        var watchdog = new NfsWatchdog(_tempDir, _podOps.Object, _settings, hostnameProvider: () => "agent-pod-from-hostname");
        Directory.Delete(_tempDir, true);

        watchdog.CheckWorkspaceHealth();
        watchdog.CheckWorkspaceHealth();

        _podOps.Verify(o => o.ReadPodStatus("agent-pod-from-hostname", "test-ns"), Times.Once);
        _podOps.Verify(o => o.DeletePod("agent-pod-from-hostname", "test-ns", _settings.NfsForceKillGracePeriodSeconds, "resolved-uid-123"), Times.Exactly(2));
        _podOps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Conflict)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    public void SelfDeleteFails_RetriesTheSameUidWithoutLookingUpAReplacement(System.Net.HttpStatusCode statusCode)
    {
        var watchdog = CreateWatchdog(forceKillThreshold: 1);
        Directory.Delete(_tempDir, true);
        _podOps.Setup(o => o.DeletePod("self", "test-ns", 30, "self-uid"))
            .Throws(new k8s.Autorest.HttpOperationException
            {
                Response = new k8s.Autorest.HttpResponseMessageWrapper(new System.Net.Http.HttpResponseMessage(statusCode), "")
            });

        watchdog.CheckWorkspaceHealth();
        watchdog.CheckWorkspaceHealth();

        watchdog.IsHealthy.ShouldBeFalse();
        watchdog.ConsecutiveFailures.ShouldBe(2);
        _podOps.Verify(o => o.DeletePod("self", "test-ns", 30, "self-uid"), Times.Exactly(2));
        _podOps.VerifyNoOtherCalls();
    }

    public void Dispose()
    {
        TentacleMetrics.Reset();

        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch
        {
            // cleanup best-effort
        }
    }
}
