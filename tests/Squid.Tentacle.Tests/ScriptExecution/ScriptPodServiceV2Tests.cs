using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using k8s.Models;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Health;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;
using Squid.Tentacle.Tests.Health;

namespace Squid.Tentacle.Tests.ScriptExecution;

/// <summary>
/// Fidelity tier: MEDIUM-MOCK — the real <see cref="ScriptPodService"/> (real workspace files, state store, tombstone
/// files, pending queue, isolation mutex) over a mocked Kubernetes API returning realistic pod objects, exactly as
/// <see cref="ScriptPodServiceTests"/> does. A restart is a new service instance over the same workspace volume.
/// </summary>
[Collection(TentacleMetricsCollection.Name)]
public class ScriptPodServiceV2Tests : IDisposable
{
    private readonly TentacleSettings _tentacleSettings;
    private readonly KubernetesSettings _kubernetesSettings;
    private readonly Mock<IKubernetesPodOperations> _ops = new();
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"squid-v2-pod-{Guid.NewGuid():N}");

    public ScriptPodServiceV2Tests()
    {
        DiskSpaceChecker.Enabled = false;
        Directory.CreateDirectory(_workspace);

        _tentacleSettings = new TentacleSettings { WorkspacePath = _workspace };
        _kubernetesSettings = new KubernetesSettings
        {
            TentacleNamespace = "test-ns",
            ScriptPodImage = "test-image@sha256:abc123def456789012345678901234567890123456789012345678901234aa77",
            ScriptPodServiceAccount = "test-sa",
            ScriptPodTimeoutSeconds = 60,
            ScriptPodCpuRequest = "25m",
            ScriptPodMemoryRequest = "100Mi",
            ScriptPodCpuLimit = "500m",
            ScriptPodMemoryLimit = "512Mi",
            PvcClaimName = "test-pvc"
        };

        _ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>())).Returns((V1Pod pod, string ns) => pod);
        _ops.Setup(o => o.ListPods(It.IsAny<string>(), It.IsAny<string>())).Returns(new V1PodList { Items = new List<V1Pod>() });
        _ops.SetupTermination();
        SetupPodLogs("");
    }

    [Fact]
    public void Start_NewScript_ReportsRunning_AndRepeatNeverCreatesASecondPod()
    {
        var service = NewService();
        var command = NewCommand("echo hi");

        var first = service.StartScript(command);
        var repeat = service.StartScript(command);

        first.State.ShouldBe(ScriptStateV2.Running);
        repeat.State.ShouldBe(ScriptStateV2.Running);
        _ops.Verify(o => o.CreatePod(It.IsAny<V1Pod>(), "test-ns"), Times.Once);
    }

    [Fact]
    public void GetStatus_RunningThenCompleted_ReportsRealContainerExitCode_MinusOneIncluded()
    {
        var service = NewService();
        var command = NewCommand("exit 1");
        service.StartScript(command);

        SetupContainer("Running", null);
        var running = service.GetStatus(new ScriptStatusRequestV2(command.ScriptTicket, 0));

        SetupContainer("Failed", -1);
        var done = service.GetStatus(new ScriptStatusRequestV2(command.ScriptTicket, 0));

        running.State.ShouldBe(ScriptStateV2.Running);
        done.State.ShouldBe(ScriptStateV2.Completed);
        done.ExitCode.ShouldBe(-1, "a real -1 container exit is a Completed result, never an unknown ticket");
    }

    [Fact]
    public void GetStatus_QueuedBehindIsolationMutex_ReportsPending()
    {
        var service = NewService();
        service.StartScript(NewCommand("echo first", ScriptIsolationLevel.FullIsolation, "mx"));
        var queued = NewCommand("echo second", ScriptIsolationLevel.FullIsolation, "mx");

        var start = service.StartScript(queued);
        var status = service.GetStatus(new ScriptStatusRequestV2(queued.ScriptTicket, 0));

        start.State.ShouldBe(ScriptStateV2.Pending);
        status.State.ShouldBe(ScriptStateV2.Pending);
    }

    [Fact]
    public void CancelOfAnUnknownTicket_FencesDelayedStartAcrossRestart()
    {
        var service = NewService();
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));

        service.GetStatus(new ScriptStatusRequestV2(ticket, 0)).State.ShouldBe(ScriptStateV2.UnknownTicket);
        service.CompleteScript(new CompleteScriptCommandV2(ticket, 0)).Outcome.ShouldBe(CompleteScriptOutcomeV2.UnknownTicket);
        var ordinary = service.CancelScript(new CancelScriptCommandV2(ticket, 0));
        ordinary.State.ShouldBe(ScriptStateV2.UnknownTicket);
        ordinary.StopConfirmed.ShouldBeFalse();
        service.GetStatus(new ScriptStatusRequestV2(ticket, 0)).State.ShouldBe(ScriptStateV2.UnknownTicket);
        service.CancelScript(new CancelScriptCommandV2(ticket, 0) { FenceUnknownTicket = true }).StopConfirmed.ShouldBeTrue();
        NewService().GetStatus(new ScriptStatusRequestV2(ticket, 0)).StopConfirmed.ShouldBeTrue();
    }

    [Fact]
    public void Complete_QueuedBehindIsolationMutex_ReturnsNotYetComplete_AndLeavesItQueued()
    {
        var service = NewService();
        service.StartScript(NewCommand("echo first", ScriptIsolationLevel.FullIsolation, "mx"));
        var queued = NewCommand("echo second", ScriptIsolationLevel.FullIsolation, "mx");
        service.StartScript(queued);

        var response = service.CompleteScript(new CompleteScriptCommandV2(queued.ScriptTicket, 0));

        response.Outcome.ShouldBe(CompleteScriptOutcomeV2.NotYetComplete);
        response.FinalStatus!.State.ShouldBe(ScriptStateV2.Pending);
        service.PendingScripts.ContainsKey(queued.ScriptTicket.TaskId).ShouldBeTrue();
    }

    [Fact]
    public void CompleteThenComplete_SecondIsAlreadyCompleted_AlsoAcrossRestart()
    {
        var service = NewService();
        var command = NewCommand("echo done");
        service.StartScript(command);
        SetupContainer("Succeeded", 0);

        var first = service.CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));
        var second = service.CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));
        var afterRestart = NewService().CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));

        first.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
        first.FinalStatus!.State.ShouldBe(ScriptStateV2.Completed);
        first.FinalStatus.ExitCode.ShouldBe(0);
        second.Outcome.ShouldBe(CompleteScriptOutcomeV2.AlreadyCompleted);
        afterRestart.Outcome.ShouldBe(CompleteScriptOutcomeV2.AlreadyCompleted);
        _ops.Verify(o => o.DeletePod(It.IsAny<string>(), "test-ns", It.IsAny<int?>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public void GetStatus_AfterComplete_ReturnsRecordedExitCode_AlsoAfterRestart_ButUnknownOnceRetentionExpired()
    {
        var service = NewService();
        var command = NewCommand("exit 9");
        service.StartScript(command);
        SetupContainer("Failed", 9);
        service.CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));
        var request = new ScriptStatusRequestV2(command.ScriptTicket, 0);

        var sameInstance = service.GetStatus(request);
        var afterRestart = NewService().GetStatus(request);
        var expiredService = NewService();
        var future = DateTimeOffset.UtcNow + ScriptTombstoneStore.DefaultRetention + TimeSpan.FromMinutes(1);
        expiredService.Tombstones = new ScriptTombstoneStore(Path.Combine(_workspace, ScriptTombstoneStore.WorkspaceDirectoryName), clock: () => future);

        sameInstance.State.ShouldBe(ScriptStateV2.Completed);
        sameInstance.ExitCode.ShouldBe(9);
        afterRestart.State.ShouldBe(ScriptStateV2.Completed);
        afterRestart.ExitCode.ShouldBe(9);
        expiredService.GetStatus(request).State.ShouldBe(ScriptStateV2.UnknownTicket);
    }

    [Fact]
    public void RestartWithRecordedExitCode_ReportsCompletedWithThatCode_ThenReleases()
    {
        var ticket = SaveState(new ScriptState { Progress = ScriptProgress.Complete, ExitCode = 12, NextLogSequence = 4 });
        var restarted = NewService();

        var status = restarted.GetStatus(new ScriptStatusRequestV2(ticket, 0));
        var complete = restarted.CompleteScript(new CompleteScriptCommandV2(ticket, 0));

        status.State.ShouldBe(ScriptStateV2.Completed);
        status.ExitCode.ShouldBe(12);
        complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
        complete.FinalStatus!.ExitCode.ShouldBe(12);
        Directory.Exists(Path.Combine(_workspace, ticket.TaskId)).ShouldBeFalse();
    }

    [Fact]
    public void RestartWithRunningStateAndNoPodTracked_ReportsResultLost_AndStartDoesNotRelaunch()
    {
        var ticket = SaveState(new ScriptState { Progress = ScriptProgress.Running });
        var restarted = NewService();

        var status = restarted.GetStatus(new ScriptStatusRequestV2(ticket, 0));
        var start = restarted.StartScript(new StartScriptCommandV2 { ScriptTicket = ticket, ScriptBody = "echo again" });
        var complete = restarted.CompleteScript(new CompleteScriptCommandV2(ticket, 0));

        status.State.ShouldBe(ScriptStateV2.ResultLost);
        start.State.ShouldBe(ScriptStateV2.ResultLost);
        complete.FinalStatus!.State.ShouldBe(ScriptStateV2.ResultLost);
        _ops.Verify(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void Cancel_RunningScript_IsIdempotent_AndCompleteStillReportsCanceled()
    {
        var service = NewService();
        var command = NewCommand("sleep 999");
        service.StartScript(command);

        var first = service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0));
        var second = service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0));
        var complete = service.CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));

        first.State.ShouldBe(ScriptStateV2.Completed);
        first.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        second.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        complete.Outcome.ShouldBe(CompleteScriptOutcomeV2.Completed);
        complete.FinalStatus!.ExitCode.ShouldBe(ScriptExitCodes.Canceled);
        _ops.Verify(o => o.DeletePod(It.IsAny<string>(), "test-ns", It.IsAny<int?>(), It.IsAny<string>()), Times.Once);
    }

    [Theory]
    [InlineData("Running", "node-1")]
    [InlineData("ContainerStatusUnknown", "node-1")]
    [InlineData("ContainerStatusUnknown", null)]
    [InlineData("InitFailed", "node-1")]
    public void NodeLost_StrictStopWaitsForTheOriginalScriptExitEvenAfterTheMissingPodGracePeriod(string reason, string? node)
    {
        var now = DateTimeOffset.UtcNow;
        var manager = new KubernetesPodManager(_ops.Object, _kubernetesSettings) { ClockForTests = () => now };
        var service = new ScriptPodService(_tentacleSettings, _kubernetesSettings, manager) { ClockForTests = () => now };
        var running = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "lost-node", requireProcessTreeStop: true);
        var next = NewCommand("echo next", ScriptIsolationLevel.FullIsolation, "lost-node", requireProcessTreeStop: true);
        var ticket = running.ScriptTicket;
        service.StartScript(running).State.ShouldBe(ScriptStateV2.Running);
        service.StartScript(next).State.ShouldBe(ScriptStateV2.Pending);
        var pod = LostNodePod(ticket, reason, node);

        service.CancelScript(new CancelScriptCommandV2(ticket, 0)).State.ShouldBe(ScriptStateV2.Pending);
        now += TimeSpan.FromHours(1);
        service.RetryPendingPodStops();
        service.CancelScript(new CancelScriptCommandV2(ticket, 0)).StopConfirmed.ShouldBeFalse();
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeTrue();
        service.PendingScripts.ContainsKey(next.ScriptTicket.TaskId).ShouldBeTrue();
        _ops.Verify(o => o.RemovePodFinalizer(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        pod.Status.ContainerStatuses = [new V1ContainerStatus { Name = "script", State = new V1ContainerState
            { Terminated = new V1ContainerStateTerminated { Reason = "Error", ExitCode = 137 } } }];
        service.RetryPendingPodStops();
        service.CancelScript(new CancelScriptCommandV2(ticket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        _ops.Verify(o => o.RemovePodFinalizer(pod.Metadata.Name, "test-ns", pod.Metadata.Uid, KubernetesPodManager.ScriptStopEvidenceFinalizer), Times.Once);
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeFalse();
        service.ActiveScripts.ContainsKey(next.ScriptTicket.TaskId).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, "ContainerStatusUnknown")]
    [InlineData(true, "Running")]
    public void NodeLost_StatusAndCompleteCannotBypassStrictStopProof(bool restart, string reason)
    {
        var service = NewService();
        var running = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "lost-node", requireProcessTreeStop: true);
        var ticket = running.ScriptTicket;
        service.StartScript(running).State.ShouldBe(ScriptStateV2.Running);
        var pod = LostNodePod(ticket, reason, "node-1");
        if (restart)
        {
            var manager = new KubernetesPodManager(_ops.Object, _kubernetesSettings);
            service = new ScriptPodService(_tentacleSettings, _kubernetesSettings, manager);
            new ScriptRecoveryService().RecoverScripts(_workspace, service, manager, service.IsolationMutex).ShouldBe(1);
        }

        service.GetStatus(new ScriptStatusRequestV2(ticket, 0)).State.ShouldBe(ScriptStateV2.Running);
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeTrue();
        service.CompleteScript(new CompleteScriptCommandV2(ticket, 0)).Outcome.ShouldBe(CompleteScriptOutcomeV2.NotYetComplete);
        service.CompleteScript(new CompleteScriptCommand(ticket, 0)).State.ShouldBe(ProcessState.Pending);
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeTrue();
        _ops.Verify(o => o.RemovePodFinalizer(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        pod.Status.ContainerStatuses = [new V1ContainerStatus { Name = "script", State = new V1ContainerState
            { Terminated = new V1ContainerStateTerminated { Reason = "Error", ExitCode = 137 } } }];
        service.GetStatus(new ScriptStatusRequestV2(ticket, 0)).State.ShouldBe(ScriptStateV2.Completed);
        service.CompleteScript(new CompleteScriptCommandV2(ticket, 0)).FinalStatus!.ExitCode.ShouldBe(137);
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeFalse();
    }

    [Fact]
    public void NodeLost_OrphanCleanupRetainsTheFinalizerUntilTheScriptExitIsKnown()
    {
        var ticket = NewCommand("sleep 999", requireProcessTreeStop: true);
        NewService().StartScript(ticket).State.ShouldBe(ScriptStateV2.Running);
        var pod = LostNodePod(ticket.ScriptTicket, "ContainerStatusUnknown", "node-1");
        pod.Metadata.DeletionTimestamp = DateTime.UtcNow.AddDays(-2);
        _ops.Setup(o => o.ListPods("test-ns", It.IsAny<string>())).Returns(new V1PodList { Items = [pod] });
        var manager = new KubernetesPodManager(_ops.Object, _kubernetesSettings);
        var monitor = new KubernetesPodMonitor(manager, NewService(), _tentacleSettings, _kubernetesSettings);

        monitor.RunOrphanCleanup();
        monitor.RunOrphanCleanup();
        _ops.Verify(o => o.RemovePodFinalizer(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        pod.Status.ContainerStatuses[0].State.Terminated.Reason = "Error";
        monitor.RunOrphanCleanup();
        _ops.Verify(o => o.RemovePodFinalizer(pod.Metadata.Name, "test-ns", pod.Metadata.Uid, KubernetesPodManager.ScriptStopEvidenceFinalizer), Times.Once);
    }

    private V1Pod LostNodePod(ScriptTicket ticket, string reason, string? node)
    {
        var name = KubernetesPodManager.GetScriptPodName(ticket.TaskId);
        var pod = _ops.ReadScriptPod(name, "Failed", acknowledgeTermination: false);
        pod.Metadata.DeletionTimestamp = DateTime.UtcNow;
        pod.Spec.NodeName = node;
        pod.Status.Reason = "NodeLost";
        var state = reason == "ContainerStatusUnknown"
            ? new V1ContainerState { Terminated = new V1ContainerStateTerminated { Reason = reason, ExitCode = 137 } }
            : new V1ContainerState { Running = new V1ContainerStateRunning() };
        pod.Status.ContainerStatuses = [new V1ContainerStatus { Name = "script", State = state }];
        if (reason == "InitFailed")
            pod.Status.InitContainerStatuses = [new V1ContainerStatus { Name = "init", State = new V1ContainerState
                { Terminated = new V1ContainerStateTerminated { Reason = "Error", ExitCode = 1 } } }];
        _ops.Setup(o => o.ReadPodStatus(name, "test-ns")).Returns(pod);
        _ops.Setup(o => o.WatchPodsAsync("test-ns", It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns(Watch(null));
        return pod;
    }

    [Fact]
    public void Cancel_AnAcceptedDeleteDoesNotReleaseTheMutexWhileThePodIsRunning()
    {
        var terminated = false;
        _ops.SetupTermination(acknowledgeTermination: () => terminated);
        var service = NewService();
        var running = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "stop-proof", requireProcessTreeStop: true);
        var waiting = NewCommand("echo next", ScriptIsolationLevel.FullIsolation, "stop-proof", requireProcessTreeStop: true);
        service.StartScript(running).State.ShouldBe(ScriptStateV2.Running);
        service.StartScript(waiting).State.ShouldBe(ScriptStateV2.Pending);

        var v1 = service.CancelScript(new CancelScriptCommand(running.ScriptTicket, 0));
        v1.State.ShouldBe(ProcessState.Pending);
        v1.StopConfirmed.ShouldBeFalse();
        var v2 = service.CancelScript(new CancelScriptCommandV2(running.ScriptTicket, 0));
        v2.State.ShouldBe(ScriptStateV2.Pending);
        v2.StopConfirmed.ShouldBeFalse();
        service.CompleteScript(new CompleteScriptCommandV2(running.ScriptTicket, 0)).Outcome.ShouldBe(CompleteScriptOutcomeV2.NotYetComplete);
        service.ActiveScripts.ContainsKey(running.ScriptTicket.TaskId).ShouldBeTrue();
        service.MutexLocks.ContainsKey(running.ScriptTicket.TaskId).ShouldBeTrue();
        service.PendingScripts.ContainsKey(waiting.ScriptTicket.TaskId).ShouldBeTrue();

        terminated = true;
        service.CancelScript(new CancelScriptCommandV2(running.ScriptTicket, 0)).StopConfirmed.ShouldBeTrue();
        service.MutexLocks.ContainsKey(running.ScriptTicket.TaskId).ShouldBeFalse();
        service.ActiveScripts.ContainsKey(waiting.ScriptTicket.TaskId).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancel_RecoversTheOriginalExitEventAfterThePodWasDeleted(bool sameUid)
    {
        var service = NewService();
        var ticket = NewCommand("sleep 999", requireProcessTreeStop: true);
        var podName = $"squid-script-{ticket.ScriptTicket.TaskId[..12]}";
        service.StartScript(ticket);
        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = podName, Uid = "original", ResourceVersion = "41",
                Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = ticket.ScriptTicket.TaskId }
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        _ops.Setup(o => o.ReadPodStatus(podName, "test-ns")).Returns(pod);
        _ops.Setup(o => o.WatchPodsAsync("test-ns", It.IsAny<string>(), It.IsAny<CancellationToken>(), "41"))
            .Returns(Watch(null));

        service.CancelScript(new CancelScriptCommand(ticket.ScriptTicket, 0)).StopConfirmed.ShouldBeFalse();
        _ops.Setup(o => o.ReadPodStatus(podName, "test-ns")).Throws(new k8s.Autorest.HttpOperationException
        {
            Response = new k8s.Autorest.HttpResponseMessageWrapper(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound), null)
        });
        pod.Metadata.Uid = sameUid ? "original" : "other";
        pod.Metadata.ResourceVersion = "42";
        pod.Status.Phase = "Succeeded";
        _ops.Setup(o => o.WatchPodsAsync("test-ns", It.IsAny<string>(), It.IsAny<CancellationToken>(), "41"))
            .Returns(Watch(pod));

        var stop = NewService().CancelScript(new CancelScriptCommandV2(ticket.ScriptTicket, 0));
        stop.StopConfirmed.ShouldBe(sameUid);
        stop.KnownTicketStopConfirmed.ShouldBe(sameUid);
        _ops.Verify(o => o.DeletePod(podName, "test-ns", It.IsAny<int?>(), It.IsAny<string>()), Times.Once);
    }

    private static async IAsyncEnumerable<(k8s.WatchEventType, V1Pod)> Watch(V1Pod? pod)
    {
        await Task.Yield();
        if (pod != null) yield return (k8s.WatchEventType.Deleted, pod);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancel_AfterWatchCompaction_RequiresTheOriginalUidInTheRelist(bool foundOriginal)
    {
        var service = NewService();
        var command = NewCommand("sleep 999", requireProcessTreeStop: true);
        service.StartScript(command);
        var name = $"squid-script-{command.ScriptTicket.TaskId[..12]}";
        var pod = _ops.ReadScriptPod(name, "Running");
        var uid = pod.Metadata.Uid;
        var label = $"squid.io/ticket-id={command.ScriptTicket.TaskId}";
        var reads = 0;
        _ops.Setup(o => o.ReadPodStatus(name, "test-ns")).Returns(() =>
        {
            if (++reads == 1) return pod;
            throw PodApiError(System.Net.HttpStatusCode.NotFound);
        });
        var stopped = _ops.ReadScriptPod(name, "Succeeded");
        stopped.Metadata.Uid = foundOriginal ? uid : "different-uid";
        stopped.Metadata.ResourceVersion = "904";
        stopped.Metadata.DeletionTimestamp = DateTime.UtcNow;
        _ops.Setup(o => o.WatchPodsAsync("test-ns", label, It.IsAny<CancellationToken>(), pod.Metadata.ResourceVersion))
            .Throws(PodApiError(System.Net.HttpStatusCode.Gone));
        _ops.Setup(o => o.ListPods("test-ns", label)).Returns(new V1PodList { Items = [stopped] });
        var ledger = ScriptTombstoneStore.ForWorkspace(_workspace);
        _ops.Setup(o => o.RemovePodFinalizer(name, "test-ns", uid, KubernetesPodManager.ScriptStopEvidenceFinalizer))
            .Callback(() => ledger.HasPodExit(command.ScriptTicket.TaskId, uid).ShouldBeTrue())
            .Returns(true);

        service.CancelScript(new CancelScriptCommand(command.ScriptTicket, 0)).KnownTicketStopConfirmed.ShouldBe(foundOriginal);
        _ops.Verify(o => o.DeletePod(name, "test-ns", It.IsAny<int?>(), uid), Times.Once);
        _ops.Verify(o => o.DeletePod(name, "test-ns", It.IsAny<int?>(), "different-uid"), Times.Never);
        if (foundOriginal)
            NewService().CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
    }

    private static k8s.Autorest.HttpOperationException PodApiError(System.Net.HttpStatusCode status)
        => new() { Response = new k8s.Autorest.HttpResponseMessageWrapper(new System.Net.Http.HttpResponseMessage(status), null) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_AfterAnUncertainCreate_FencesLatePodAndReleasesMutex(bool restart)
    {
        var service = NewService();
        var command = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "unknown-create", requireProcessTreeStop: true);
        var peer = NewCommand("echo peer", ScriptIsolationLevel.FullIsolation, "unknown-create", requireProcessTreeStop: true);
        using var inCreate = new ManualResetEventSlim();
        using var allowTimeout = new ManualResetEventSlim();
        V1Pod? delayed = null;
        _ops.Setup(o => o.CreatePod(It.Is<V1Pod>(pod => pod.Metadata.Labels["squid.io/ticket-id"] == command.ScriptTicket.TaskId),
                It.IsAny<string>()))
            .Returns((V1Pod pod, string _) =>
            {
                delayed = pod;
                inCreate.Set();
                if (!allowTimeout.Wait(TimeSpan.FromSeconds(10))) throw new InvalidOperationException("test timed out");
                throw new TimeoutException("create outcome unknown");
            });
        var start = Task.Run(() => service.StartScript(command));
        try
        {
            inCreate.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            service.CancelScript(new CancelScriptCommand(command.ScriptTicket, 0)).StopConfirmed.ShouldBeFalse();
            service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeTrue();
        }
        finally { allowTimeout.Set(); }
        (await start.WaitAsync(TimeSpan.FromSeconds(10))).State.ShouldBe(ScriptStateV2.Pending);
        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeTrue();

        if (restart)
        {
            service = NewService();
            new ScriptRecoveryService().RecoverScripts(_workspace, service,
                new KubernetesPodManager(_ops.Object, _kubernetesSettings), service.IsolationMutex).ShouldBe(1);
        }

        service.StartScript(peer).State.ShouldBe(ScriptStateV2.Pending);
        service.RetryPendingPodStops();
        service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeFalse();
        service.ActiveScripts.ContainsKey(peer.ScriptTicket.TaskId).ShouldBeTrue();

        delayed!.Spec.Volumes.ShouldContain(volume => volume.Name == "squid-script-activation" && volume.ConfigMap.Optional == false);
        delayed.Metadata.Uid = "delayed-uid";
        service.RetireBlockedScriptPod(delayed, command.ScriptTicket.TaskId).ShouldBeTrue();
        _ops.Verify(o => o.ActivateScriptPod(delayed, It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _ops.Verify(o => o.DeletePod(delayed.Metadata.Name, "test-ns", 0, "delayed-uid"), Times.Once);
    }

    [Fact]
    public void Cancel_FinalizerPatchFailureKeepsStopPendingUntilRetrySucceeds()
    {
        var service = NewService();
        var command = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "patch-retry", requireProcessTreeStop: true);
        service.StartScript(command).State.ShouldBe(ScriptStateV2.Running);
        var ticket = command.ScriptTicket;
        var name = $"squid-script-{ticket.TaskId[..12]}";
        var patched = false;
        _ops.Setup(o => o.RemovePodFinalizer(name, "test-ns", "uid-" + name, KubernetesPodManager.ScriptStopEvidenceFinalizer))
            .Returns(() => patched ? true : throw PodApiError(System.Net.HttpStatusCode.Forbidden));

        service.CancelScript(new CancelScriptCommandV2(ticket, 0)).StopConfirmed.ShouldBeFalse();
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeTrue();
        ScriptTombstoneStore.ForWorkspace(_workspace).HasPodExit(ticket.TaskId, "uid-" + name).ShouldBeTrue();

        patched = true;
        service.RetryPendingPodStops();
        service.CancelScript(new CancelScriptCommandV2(ticket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeFalse();
    }

    [Fact]
    public void Cancel_AfterUncertainActivation_HoldsMutexUntilTheOriginalUidStops()
    {
        var service = NewService();
        var command = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "unknown-activation", requireProcessTreeStop: true);
        V1Pod? created = null;
        _ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), "test-ns")).Returns((V1Pod pod, string _) =>
        {
            pod.Metadata.Uid = "uid-" + pod.Metadata.Name;
            pod.Metadata.ResourceVersion = "1";
            created = pod;
            return pod;
        });
        _ops.Setup(o => o.ActivateScriptPod(It.IsAny<V1Pod>(), "test-ns", It.IsAny<string>()))
            .Throws(new TimeoutException("activation outcome unknown"));

        service.StartScript(command).State.ShouldBe(ScriptStateV2.Pending);
        service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0)).StopConfirmed.ShouldBeFalse();
        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeTrue();

        _ops.Setup(o => o.ListPods("test-ns", $"squid.io/ticket-id={command.ScriptTicket.TaskId}"))
            .Returns(new V1PodList { Items = [created!] });
        service.RetryPendingPodStops();
        service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeFalse();
    }

    [Fact]
    public void Start_LaunchFailure_IsAnAgentAssertedCompletedResult()
    {
        _ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>())).Throws(new InvalidOperationException("quota exceeded"));
        var service = NewService();
        var command = NewCommand("echo x");

        var status = service.StartScript(command);

        status.State.ShouldBe(ScriptStateV2.Completed);
        status.ExitCode.ShouldBe(ScriptExitCodes.Fatal);
        service.StartScript(command).ExitCode.ShouldBe(ScriptExitCodes.Fatal, "a repeated Start returns the same result without another launch attempt");
        _ops.Verify(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public void Cancel_RejectedPreLaunchTicketInTerminalResults_PreservesStartFenceEpochAndSatisfiesConfirmsStopFor()
    {
        _kubernetesSettings.MaxPendingScripts = 0;
        var service = NewService();
        var holder = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "full-queue-mutex");
        service.StartScript(holder).State.ShouldBe(ScriptStateV2.Running);

        // Second isolated script is rejected pre-launch (queue full) -> placed in _terminalResults with no pod launched.
        var rejected = NewCommand("echo rejected", ScriptIsolationLevel.FullIsolation, "full-queue-mutex");
        var startResponse = service.StartScript(rejected);
        startResponse.State.ShouldBe(ScriptStateV2.Completed);
        startResponse.ExitCode.ShouldBe(ScriptExitCodes.Fatal);

        var cancel = service.CancelScript(new CancelScriptCommandV2(rejected.ScriptTicket, 0));

        cancel.State.ShouldBe(ScriptStateV2.Completed);
        cancel.ExitCode.ShouldBe(ScriptExitCodes.Fatal);
        cancel.StopConfirmed.ShouldBeTrue();
        cancel.KnownTicketStopConfirmed.ShouldBeFalse();
        cancel.StartFenceEpoch.ShouldBe(ScriptTombstoneStore.StopFenceEpoch);
        cancel.Logs.ShouldContain(l => l.Text.Contains("pending queue full"));

        var status = new AgentScriptStatus(cancel.Ticket, AgentScriptState.Completed, cancel.ExitCode, cancel.Logs, cancel.NextLogSequence)
        {
            StopConfirmed = cancel.StopConfirmed,
            KnownTicketStopConfirmed = cancel.KnownTicketStopConfirmed,
            StartFenceEpoch = cancel.StartFenceEpoch
        };
        status.ConfirmsStopFor(rejected.ScriptTicket, ScriptTombstoneStore.StopFenceEpoch).ShouldBeTrue();
        status.ConfirmsStopFor(rejected.ScriptTicket).ShouldBeFalse();
        status.ConfirmsStopFor(rejected.ScriptTicket, Guid.NewGuid().ToString("N")).ShouldBeFalse();
    }

    [Fact]
    public void Cancel_LostResultTicketInTerminalResults_StaysPendingWithoutStopConfirmation()
    {
        var service = NewService();
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        service.InjectLostResult(ticket.TaskId, [new ProcessOutput(ProcessOutputSource.StdErr, "Pod not found after agent restart")]);

        var cancel = service.CancelScript(new CancelScriptCommandV2(ticket, 0));

        cancel.State.ShouldBe(ScriptStateV2.Pending);
        cancel.StopConfirmed.ShouldBeFalse();
    }

    [Fact]
    public void MonitorOrphanSweep_SkipsTombstoneDirectory()
    {
        var service = NewService();
        var command = NewCommand("echo done");
        service.StartScript(command);
        SetupContainer("Succeeded", 0);
        service.CompleteScript(new CompleteScriptCommandV2(command.ScriptTicket, 0));
        var tombstones = Path.Combine(_workspace, ScriptTombstoneStore.WorkspaceDirectoryName);
        Directory.SetLastWriteTimeUtc(tombstones, DateTime.UtcNow - TimeSpan.FromDays(30));

        var podManager = new KubernetesPodManager(_ops.Object, _kubernetesSettings);
        var monitor = new KubernetesPodMonitor(podManager, service, _tentacleSettings, _kubernetesSettings);
        InvokeOrphanSweep(monitor);

        Directory.Exists(tombstones).ShouldBeTrue("the pod monitor's age-based orphan sweep must not delete the completion tombstones");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetStatus_ExternallyForceDeletedPod_StaysPendingDuringGraceWindowThenSettlesAsPodNotFoundAndReleasesMutex(bool sawEndMarker)
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var podManager = new KubernetesPodManager(_ops.Object, _kubernetesSettings) { ClockForTests = () => now };
        var service = new ScriptPodService(_tentacleSettings, _kubernetesSettings, podManager) { ClockForTests = () => now };
        var running = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "force-delete-mutex", requireProcessTreeStop: true);
        var queued = NewCommand("echo next", ScriptIsolationLevel.FullIsolation, "force-delete-mutex", requireProcessTreeStop: true);

        service.StartScript(running).State.ShouldBe(ScriptStateV2.Running);
        service.StartScript(queued).State.ShouldBe(ScriptStateV2.Pending);
        service.ActiveScripts[running.ScriptTicket.TaskId].EosDetected = sawEndMarker;

        var podName = $"squid-script-{running.ScriptTicket.TaskId[..12]}";
        _ops.Setup(o => o.ReadPodStatus(podName, "test-ns")).Throws(PodApiError(System.Net.HttpStatusCode.NotFound));
        _ops.SetupSequence(o => o.ListPods("test-ns", $"squid.io/ticket-id={running.ScriptTicket.TaskId}"))
            .Throws(new IOException("API unavailable"))
            .Returns(new V1PodList { Items = [] });

        // During the grace window, transient 404 stays Pending and holds the mutex.
        service.GetStatus(new ScriptStatusRequestV2(running.ScriptTicket, 0)).State.ShouldBe(ScriptStateV2.Pending);
        service.MutexLocks.ContainsKey(running.ScriptTicket.TaskId).ShouldBeTrue();

        // After the grace period a failed lookup still leaves the pod's whereabouts unknown.
        now += TimeSpan.FromSeconds(31);
        service.GetStatus(new ScriptStatusRequestV2(running.ScriptTicket, 0)).State.ShouldBe(ScriptStateV2.Pending);
        service.MutexLocks.ContainsKey(running.ScriptTicket.TaskId).ShouldBeTrue();

        var settled = service.GetStatus(new ScriptStatusRequestV2(running.ScriptTicket, 0));
        settled.State.ShouldBe(ScriptStateV2.Completed);
        settled.ExitCode.ShouldBe(ScriptExitCodes.PodNotFound);
        service.MutexLocks.ContainsKey(running.ScriptTicket.TaskId).ShouldBeFalse();
        service.ActiveScripts.ContainsKey(queued.ScriptTicket.TaskId).ShouldBeTrue();
    }

    [Fact]
    public void Cancel_ExternallyForceDeletedObservedPod_StaysPendingDuringGraceWindowThenSettlesAndReleasesMutex()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var podManager = new KubernetesPodManager(_ops.Object, _kubernetesSettings) { ClockForTests = () => now };
        var service = new ScriptPodService(_tentacleSettings, _kubernetesSettings, podManager) { ClockForTests = () => now };
        var command = NewCommand("sleep 999", ScriptIsolationLevel.FullIsolation, "cancel-force-delete-mutex", requireProcessTreeStop: true);
        var podName = $"squid-script-{command.ScriptTicket.TaskId[..12]}";
        service.StartScript(command);

        _ops.Setup(o => o.ReadPodStatus(podName, "test-ns")).Throws(PodApiError(System.Net.HttpStatusCode.NotFound));
        _ops.Setup(o => o.ListPods("test-ns", $"squid.io/ticket-id={command.ScriptTicket.TaskId}"))
            .Returns(new V1PodList { Items = [] });
        _ops.Setup(o => o.WatchPodsAsync("test-ns", It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns(Watch(null));

        // First cancel within grace window stays Pending.
        var initial = service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0));
        initial.State.ShouldBe(ScriptStateV2.Pending);
        initial.StopConfirmed.ShouldBeFalse();
        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeTrue();

        // Once absent past the 30s grace window, cancel settles cleanly and releases the mutex.
        now += TimeSpan.FromSeconds(31);
        var settled = service.CancelScript(new CancelScriptCommandV2(command.ScriptTicket, 0));
        settled.State.ShouldBe(ScriptStateV2.Completed);
        settled.StopConfirmed.ShouldBeTrue();
        settled.KnownTicketStopConfirmed.ShouldBeTrue();
        service.MutexLocks.ContainsKey(command.ScriptTicket.TaskId).ShouldBeFalse();
    }

    [Fact]
    public void Cancel_PreUpgradeMissingPodWithoutObservation_StaysPendingDuringGraceWindowThenSettles()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var podManager = new KubernetesPodManager(_ops.Object, _kubernetesSettings) { ClockForTests = () => now };
        var service = new ScriptPodService(_tentacleSettings, _kubernetesSettings, podManager) { ClockForTests = () => now };
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        service.InjectLostResult(ticket.TaskId, [new ProcessOutput(ProcessOutputSource.StdErr, "Pod not found after agent restart")]);

        _ops.Setup(o => o.ListPods("test-ns", $"squid.io/ticket-id={ticket.TaskId}"))
            .Returns(new V1PodList { Items = [] });

        var initial = service.CancelScript(new CancelScriptCommandV2(ticket, 0));
        initial.State.ShouldBe(ScriptStateV2.Pending);
        initial.StopConfirmed.ShouldBeFalse();

        now += TimeSpan.FromSeconds(31);
        var settled = service.CancelScript(new CancelScriptCommandV2(ticket, 0));
        settled.State.ShouldBe(ScriptStateV2.Completed);
        settled.StopConfirmed.ShouldBeTrue();
        settled.KnownTicketStopConfirmed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(ScriptStateV2.Completed, 42)]
    [InlineData(ScriptStateV2.ResultLost, 0)]
    public void GetStatusV2_WhenTicketIsStartFencedWithTombstone_PreservesRecordedOutcome(ScriptStateV2 expectedState, int expectedExitCode)
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var ledger = ScriptTombstoneStore.ForWorkspace(_workspace);
        ledger.Write(new ScriptTombstone(ticket.TaskId, expectedState, expectedExitCode, DateTimeOffset.UtcNow));
        ledger.FenceStart(ticket.TaskId, knownTicket: true);

        var service = NewService();
        var status = service.GetStatus(new ScriptStatusRequestV2(ticket, 0));

        status.State.ShouldBe(expectedState);
        status.ExitCode.ShouldBe(expectedExitCode);
        status.StopConfirmed.ShouldBeTrue();
        status.KnownTicketStopConfirmed.ShouldBeTrue();
    }

    private static void InvokeOrphanSweep(KubernetesPodMonitor monitor)
    {
        var method = typeof(KubernetesPodMonitor).GetMethod("CleanupOrphanedWorkspaces", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        method.Invoke(monitor, null);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private ScriptPodService NewService()
    {
        var podManager = new KubernetesPodManager(_ops.Object, _kubernetesSettings);

        return new ScriptPodService(_tentacleSettings, _kubernetesSettings, podManager);
    }

    private static StartScriptCommandV2 NewCommand(string body, ScriptIsolationLevel isolation = ScriptIsolationLevel.NoIsolation, string? mutexName = null, bool requireProcessTreeStop = false)
        => new() { ScriptTicket = new ScriptTicket(Guid.NewGuid().ToString("N")), ScriptBody = body, Isolation = isolation, IsolationMutexName = mutexName, ScriptIsolationMutexTimeout = TimeSpan.FromMinutes(5), RequireProcessTreeStop = requireProcessTreeStop };

    private ScriptTicket SaveState(ScriptState state)
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        state.TicketId = ticket.TaskId;
        state.CreatedAt = DateTimeOffset.UtcNow;
        new ScriptStateStore(Path.Combine(_workspace, ticket.TaskId)).Save(state);

        return ticket;
    }

    private void SetupContainer(string phase, int? exitCode)
    {
        var state = exitCode is { } code
            ? new V1ContainerState { Terminated = new V1ContainerStateTerminated { ExitCode = code } }
            : new V1ContainerState { Running = new V1ContainerStateRunning() };

        _ops.Setup(o => o.ReadPodStatus(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string name, string _) =>
            {
                var pod = _ops.ReadScriptPod(name, phase);
                pod.Status.ContainerStatuses = [new V1ContainerStatus { Name = "script", State = state }];
                return pod;
            });
    }

    private void SetupPodLogs(string logs)
    {
        _ops.Setup(o => o.ReadPodLog(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>()))
            .Returns(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(logs)));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); } catch { }
    }
}
