using System;
using System.Collections.Generic;
using System.IO;
using k8s.Models;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.Tests.Health;
using Squid.Tentacle.Tests.ScriptExecution;

namespace Squid.Tentacle.Tests.Kubernetes;

[Collection(TentacleMetricsCollection.Name)]
public class KubernetesPodMonitorIntegrationTests : IDisposable
{
    private readonly Mock<IKubernetesPodOperations> _ops;
    private readonly string _tempWorkspace;

    public KubernetesPodMonitorIntegrationTests()
    {
        _tempWorkspace = Path.Combine(Path.GetTempPath(), $"squid-integration-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempWorkspace);

        DiskSpaceChecker.Enabled = false;

        _ops = new Mock<IKubernetesPodOperations>();
        _ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>()))
            .Returns((V1Pod pod, string ns) => pod);
        _ops.Setup(o => o.ListPods(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new V1PodList { Items = new List<V1Pod>() });
    }

    [Fact]
    public void FailPendingPods_FullLifecycle_MutexReleasedAndPendingLaunched()
    {
        var kubernetesSettings = new KubernetesSettings
        {
            TentacleNamespace = "test-ns",
            ScriptPodImage = "squid-tentacle:latest",
            PendingPodTimeoutMinutes = 5,
            ScriptPodCpuRequest = "25m",
            ScriptPodMemoryRequest = "100Mi",
            ScriptPodCpuLimit = "500m",
            ScriptPodMemoryLimit = "512Mi"
        };

        var tentacleSettings = new TentacleSettings { WorkspacePath = _tempWorkspace };
        var podManager = new KubernetesPodManager(_ops.Object, kubernetesSettings);
        var service = new ScriptPodService(tentacleSettings, kubernetesSettings, podManager);
        var monitor = new KubernetesPodMonitor(podManager, service, tentacleSettings, kubernetesSettings);

        // Step 1: Start an isolated script — acquires mutex
        var command1 = new StartScriptCommand(
            new ScriptTicket(Guid.NewGuid().ToString("N")),
            "echo first", ScriptIsolationLevel.FullIsolation, TimeSpan.FromMinutes(5), "integration-mutex", Array.Empty<string>(), null, TimeSpan.Zero);
        service.StartScript(command1);
        var ticket1 = command1.ScriptTicket;
        var ticketId1 = ticket1.TaskId;
        var podName1 = $"squid-script-{ticketId1[..12]}";

        service.ActiveScripts.ContainsKey(ticketId1).ShouldBeTrue();
        service.MutexLocks.ContainsKey(ticketId1).ShouldBeTrue();

        // Step 2: Enqueue a second script with the same FullIsolation mutex — stays pending
        var command2 = new StartScriptCommand(
            new ScriptTicket(Guid.NewGuid().ToString("N")),
            "echo second", ScriptIsolationLevel.FullIsolation, TimeSpan.FromMinutes(5), "integration-mutex", Array.Empty<string>(), null, TimeSpan.Zero);
        var startResponse2 = service.StartScript(command2);

        startResponse2.State.ShouldBe(ProcessState.Pending);
        service.PendingScripts.ContainsKey(command2.ScriptTicket.TaskId).ShouldBeTrue();
        service.ActiveScripts.ContainsKey(command2.ScriptTicket.TaskId).ShouldBeFalse();

        // Step 3: Simulate pod1 stuck in Pending for 10 minutes
        var pendingPod1 = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = podName1,
                Uid = "uid-" + podName1,
                CreationTimestamp = DateTime.UtcNow.AddMinutes(-10),
                Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = ticketId1 }
            },
            Status = new V1PodStatus { Phase = "Pending" }
        };
        _ops.Setup(o => o.ListPods("test-ns", It.Is<string>(s => s.Contains("managed-by"))))
            .Returns(new V1PodList { Items = new List<V1Pod> { pendingPod1 } });

        _ops.Setup(o => o.ReadPodStatus(podName1, "test-ns"))
            .Returns(pendingPod1);

        // Step 4: Run FailPendingPods
        monitor.FailPendingPods();

        // Step 5: Verify ticket1 was failed
        var status1 = service.GetStatus(new ScriptStatusRequest(ticket1, 0));
        status1.State.ShouldBe(ProcessState.Complete);
        status1.ExitCode.ShouldBe(ScriptExitCodes.Timeout);
        status1.Logs.ShouldContain(l => l.Text.Contains("stuck in Pending"));

        // Step 6: Verify ticket1 mutex was released and ticket2 was automatically launched
        service.MutexLocks.ContainsKey(ticketId1).ShouldBeFalse();
        service.PendingScripts.ContainsKey(command2.ScriptTicket.TaskId).ShouldBeFalse();
        service.ActiveScripts.ContainsKey(command2.ScriptTicket.TaskId).ShouldBeTrue();

        // Step 7: Pod was deleted
        _ops.Verify(o => o.DeletePod(podName1, "test-ns", It.IsAny<int?>(), It.IsAny<string>()), Times.Once);

        // Step 8: New pod was created for ticket2
        _ops.Verify(o => o.CreatePod(It.IsAny<V1Pod>(), "test-ns"), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailPendingPods_RetriesUntilExitAndFinalizerRemoval_ThenReleasesMutex(bool restartAgent)
    {
        var kubernetesSettings = new KubernetesSettings
        {
            TentacleNamespace = "test-ns",
            ScriptPodImage = "test-image@sha256:abc123def456789012345678901234567890123456789012345678901234aa77",
            ScriptPodServiceAccount = "test-sa",
            ScriptPodTimeoutSeconds = 60,
            ScriptPodCpuRequest = "25m",
            ScriptPodMemoryRequest = "100Mi",
            ScriptPodCpuLimit = "500m",
            ScriptPodMemoryLimit = "512Mi",
            PvcClaimName = "test-pvc",
            PendingPodTimeoutMinutes = 5
        };

        var tentacleSettings = new TentacleSettings { WorkspacePath = _tempWorkspace };
        var podManager = new KubernetesPodManager(_ops.Object, kubernetesSettings);
        var service = new ScriptPodService(tentacleSettings, kubernetesSettings, podManager);
        var monitor = new KubernetesPodMonitor(podManager, service, tentacleSettings, kubernetesSettings);

        // Step 1: Start an isolated strict-stop script (Runbook mode) — acquires mutex and attaches stop-evidence finalizer
        var command1 = new StartScriptCommand(
            new ScriptTicket(Guid.NewGuid().ToString("N")),
            "echo first", ScriptIsolationLevel.FullIsolation, TimeSpan.FromMinutes(5), "integration-mutex", Array.Empty<string>(), null, TimeSpan.Zero)
        {
            RequireProcessTreeStop = true
        };
        service.StartScript(command1);
        var ticket1 = command1.ScriptTicket;
        var ticketId1 = ticket1.TaskId;
        var podName1 = service.ActiveScripts[ticketId1].PodName;

        // Step 2: Start a second isolated script — should be pending
        var command2 = new StartScriptCommand(
            new ScriptTicket(Guid.NewGuid().ToString("N")),
            "echo first", ScriptIsolationLevel.FullIsolation, TimeSpan.FromMinutes(5), "integration-mutex", Array.Empty<string>(), null, TimeSpan.Zero);
        service.StartScript(command2);
        var ticket2 = command2.ScriptTicket;
        service.PendingScripts.ContainsKey(ticket2.TaskId).ShouldBeTrue();
        service.ActiveScripts.ContainsKey(ticketId1).ShouldBeTrue();

        // Step 3: Simulate pod stuck in Pending for longer than timeout
        _ops.Setup(o => o.ListPods("test-ns", It.Is<string>(s => s.Contains("managed-by"))))
            .Returns(new V1PodList
            {
                Items = new List<V1Pod>
                {
                    new()
                    {
                        Metadata = new V1ObjectMeta
                        {
                            Name = podName1,
                            Uid = "uid-" + podName1,
                            CreationTimestamp = DateTime.UtcNow.AddMinutes(-10),
                            Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = ticketId1 }
                        },
                        Status = new V1PodStatus { Phase = "Pending" }
                    }
                }
            });

        var exited = false;
        var finalizerRemoved = false;
        var allowFinalizerRemoval = false;
        var uid = "uid-" + podName1;
        _ops.Setup(o => o.ReadPodStatus(podName1, "test-ns")).Returns(() =>
        {
            var pod = _ops.ReadScriptPod(podName1, "Pending", exited);
            pod.Spec.NodeName = "assigned-node";
            if (pod.Metadata.DeletionTimestamp != null && !exited) pod.Status.Phase = "Running";
            if (finalizerRemoved) pod.Metadata.Finalizers = [];
            return pod;
        });
        _ops.Setup(o => o.RemovePodFinalizer(podName1, "test-ns", uid, KubernetesPodManager.ScriptStopEvidenceFinalizer))
            .Returns(() =>
            {
                service.MutexLocks.ContainsKey(ticketId1).ShouldBeTrue("finalizer removal precedes mutex release");
                service.ActiveScripts.ContainsKey(ticketId1).ShouldBeTrue();
                if (!allowFinalizerRemoval) throw new IOException("Injected API failure removing finalizer");
                return finalizerRemoved = true;
            });

        // Deletion is accepted, and the Pod begins running before the kubelet stops it.
        monitor.FailPendingPods();
        service.GetStatus(new ScriptStatusRequest(ticket1, 0)).State.ShouldBe(ProcessState.Pending);
        service.CompleteScript(new CompleteScriptCommand(ticket1, 0)).State.ShouldBe(ProcessState.Pending);
        service.CompleteScript(new CompleteScriptCommandV2(ticket1, 0)).Outcome.ShouldBe(CompleteScriptOutcomeV2.NotYetComplete);
        service.MutexLocks.ContainsKey(ticketId1).ShouldBeTrue();
        service.PendingScripts.ContainsKey(ticket2.TaskId).ShouldBeTrue();
        _ops.Verify(o => o.RemovePodFinalizer(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        // Once claimed, the timeout is retried even if the Pod no longer appears Pending in List.
        _ops.Setup(o => o.ListPods("test-ns", It.Is<string>(s => s.Contains("managed-by"))))
            .Returns(new V1PodList { Items = [] });
        if (restartAgent)
        {
            service = new ScriptPodService(tentacleSettings, kubernetesSettings, podManager);
            monitor = new KubernetesPodMonitor(podManager, service, tentacleSettings, kubernetesSettings);
            new ScriptRecoveryService().RecoverScripts(_tempWorkspace, service, podManager, service.IsolationMutex).ShouldBe(1);
            service.StartScript(command2).State.ShouldBe(ProcessState.Pending);
        }

        exited = true;
        monitor.FailPendingPods();
        service.GetStatus(new ScriptStatusRequestV2(ticket1, 0)).State.ShouldBe(ScriptStateV2.Pending);
        service.MutexLocks.ContainsKey(ticketId1).ShouldBeTrue();
        service.PendingScripts.ContainsKey(ticket2.TaskId).ShouldBeTrue();

        allowFinalizerRemoval = true;
        monitor.FailPendingPods();

        // Step 5: Verify ticket1 was failed
        service.ActiveScripts.ContainsKey(ticketId1).ShouldBeFalse();

        var status1 = service.GetStatus(new ScriptStatusRequest(ticket1, 0));
        status1.State.ShouldBe(ProcessState.Complete);
        status1.ExitCode.ShouldBe(ScriptExitCodes.Timeout);

        // Step 6: Verify ticket2 was dequeued and launched (mutex released)
        service.PendingScripts.ShouldBeEmpty();
        service.ActiveScripts.ContainsKey(ticket2.TaskId).ShouldBeTrue();

        // Step 7: Pod was deleted
        _ops.Verify(o => o.DeletePod(podName1, "test-ns", 30, uid), Times.Once);
        _ops.Verify(o => o.RemovePodFinalizer(podName1, "test-ns", uid, KubernetesPodManager.ScriptStopEvidenceFinalizer), Times.Exactly(2));

        // Step 8: New pod was created for ticket2
        _ops.Verify(o => o.CreatePod(It.IsAny<V1Pod>(), "test-ns"), Times.Exactly(2));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempWorkspace))
                Directory.Delete(_tempWorkspace, recursive: true);
        }
        catch { }
    }
}
