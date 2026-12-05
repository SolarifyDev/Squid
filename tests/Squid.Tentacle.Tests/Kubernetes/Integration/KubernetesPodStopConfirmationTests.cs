using k8s;
using k8s.Models;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Constants;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.Tentacle.Tests.Kubernetes.Integration;

public sealed class KubernetesPodStopConfirmationTests
{
    internal const string KubeconfigVariable = "SQUID_POD_STOP_E2E_KUBECONFIG";
    private const string Namespace = "default";

    [LiveKubernetesFact]
    public async Task PendingTimeout_UnscheduledPodWithoutContainerStatus_ReleasesItsFinalizer()
    {
        using var client = new k8s.Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(
            Environment.GetEnvironmentVariable(KubeconfigVariable)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var podName = $"squid-pending-proof-{ticket.TaskId[..12]}";
        var workspace = Directory.CreateTempSubdirectory("squid-pending-proof-");
        var operations = new KubernetesPodOperations(client);
        var settings = new KubernetesSettings
        {
            TentacleNamespace = Namespace, PendingPodTimeoutMinutes = 0, ReleaseName = podName
        };
        var tentacleSettings = new TentacleSettings { WorkspacePath = workspace.FullName };
        var manager = new KubernetesPodManager(operations, settings);
        var service = new ScriptPodService(tentacleSettings, settings, manager);
        var monitor = new KubernetesPodMonitor(manager, service, tentacleSettings, settings);

        try
        {
            var pending = await client.CoreV1.CreateNamespacedPodAsync(new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = podName,
                    Labels = new Dictionary<string, string>
                    {
                        ["squid.io/ticket-id"] = ticket.TaskId,
                        ["app.kubernetes.io/managed-by"] = "kubernetes-agent",
                        ["app.kubernetes.io/instance"] = podName
                    },
                    Finalizers = [KubernetesPodManager.ScriptStopEvidenceFinalizer]
                },
                Spec = new V1PodSpec
                {
                    NodeSelector = new Dictionary<string, string> { ["squid.io/test-scheduler-unavailable"] = ticket.TaskId },
                    RestartPolicy = "Never",
                    Containers = [new V1Container { Name = "script", Image = "nginx:stable-alpine" }]
                }
            }, Namespace, cancellationToken: deadline.Token);

            while (pending.Status?.Phase != "Pending")
            {
                await Task.Delay(100, deadline.Token);
                pending = await client.CoreV1.ReadNamespacedPodStatusAsync(podName, Namespace, cancellationToken: deadline.Token);
            }

            string.IsNullOrEmpty(pending.Spec.NodeName).ShouldBeTrue();
            service.IsolationMutex.TryAcquire(ScriptIsolationLevel.FullIsolation, ticket.TaskId, out var mutex).ShouldBeTrue();
            service.RestoreActiveScript(new ScriptPodContext(ticket.TaskId, podName, Path.Combine(workspace.FullName, ticket.TaskId), ""), mutex);

            monitor.FailPendingPods();
            while (service.ActiveScripts.ContainsKey(ticket.TaskId))
            {
                await Task.Delay(200, deadline.Token);
                monitor.FailPendingPods();
            }

            service.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeFalse();
            service.GetStatus(new ScriptStatusRequest(ticket, 0)).ExitCode.ShouldBe(ScriptExitCodes.Timeout);
            while ((await client.CoreV1.ListNamespacedPodAsync(Namespace, labelSelector: $"squid.io/ticket-id={ticket.TaskId}",
                       cancellationToken: deadline.Token)).Items.Count != 0)
                await Task.Delay(200, deadline.Token);
            service.CancelScript(new CancelScriptCommandV2(ticket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        }
        finally
        {
            try
            {
                var pod = operations.ReadPodStatus(podName, Namespace);
                operations.RemovePodFinalizer(podName, Namespace, pod.Metadata.Uid, KubernetesPodManager.ScriptStopEvidenceFinalizer);
                operations.DeletePod(podName, Namespace, 1, pod.Metadata.Uid);
            }
            catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { }
            finally { workspace.Delete(recursive: true); }
        }
    }

    [LiveKubernetesFact]
    public async Task PodDeletedBeforeFirstCancel_KubeletExitSurvivesUntilANewAgentRecordsIt()
    {
        using var client = new k8s.Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(
            Environment.GetEnvironmentVariable(KubeconfigVariable)));
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var podName = $"squid-stop-proof-{ticket.TaskId[..12]}";
        var workspace = Directory.CreateTempSubdirectory("squid-pod-stop-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var operations = new KubernetesPodOperations(client);
        var settings = new KubernetesSettings { TentacleNamespace = Namespace, ScriptPodGracePeriodSeconds = 20 };

        ScriptPodService NewAgent() => new(new TentacleSettings { WorkspacePath = workspace.FullName }, settings,
            new KubernetesPodManager(operations, settings));

        try
        {
            new ScriptTombstoneStore(Path.Combine(workspace.FullName, ScriptTombstoneStore.WorkspaceDirectoryName))
                .RecordLaunchIntent(ticket.TaskId);
            var created = await client.CoreV1.CreateNamespacedPodAsync(new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = podName,
                    Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = ticket.TaskId },
                    Finalizers = [KubernetesPodManager.ScriptStopEvidenceFinalizer]
                },
                Spec = new V1PodSpec
                {
                    RestartPolicy = "Never",
                    Containers =
                    [
                        new V1Container
                        {
                            Name = "script", Image = "nginx:stable-alpine", ImagePullPolicy = "IfNotPresent",
                            Command = ["/bin/sh", "-c", "trap 'sleep 4 && exit 17' TERM; touch /tmp/ready; while true; do sleep 0.1; done"],
                            ReadinessProbe = new V1Probe { Exec = new V1ExecAction(["test", "-f", "/tmp/ready"]), PeriodSeconds = 1 }
                        }
                    ]
                }
            }, Namespace, cancellationToken: deadline.Token);

            while ((await client.CoreV1.ReadNamespacedPodStatusAsync(podName, Namespace, cancellationToken: deadline.Token))
                .Status.ContainerStatuses?.Any(container => container.Ready) != true)
                await Task.Delay(200, deadline.Token);

            var staleDelete = Should.Throw<k8s.Autorest.HttpOperationException>(
                () => operations.DeletePod(podName, Namespace, 0, Guid.NewGuid().ToString()));
            staleDelete.Response.StatusCode.ShouldBe(System.Net.HttpStatusCode.Conflict);
            operations.ReadPodStatus(podName, Namespace).Metadata.DeletionTimestamp.ShouldBeNull();

            operations.DeletePod(podName, Namespace, 20, created.Metadata.Uid);
            while ((await client.CoreV1.ReadNamespacedPodStatusAsync(podName, Namespace, cancellationToken: deadline.Token))
                .Status.ContainerStatuses?.Any(container => container.State?.Terminated is { Reason: not "ContainerStatusUnknown" }) != true)
                await Task.Delay(200, deadline.Token);

            var afterRestart = NewAgent().CancelScript(new CancelScriptCommandV2(ticket, 0));
            afterRestart.StopConfirmed.ShouldBeTrue();
            afterRestart.KnownTicketStopConfirmed.ShouldBeTrue();

            while ((await client.CoreV1.ListNamespacedPodAsync(Namespace, labelSelector: $"squid.io/ticket-id={ticket.TaskId}",
                       cancellationToken: deadline.Token)).Items.Count != 0)
                await Task.Delay(200, deadline.Token);
            NewAgent().CancelScript(new CancelScriptCommand(ticket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
        }
        finally
        {
            try
            {
                var pod = operations.ReadPodStatus(podName, Namespace);
                operations.RemovePodFinalizer(podName, Namespace, pod.Metadata.Uid, KubernetesPodManager.ScriptStopEvidenceFinalizer);
                operations.DeletePod(podName, Namespace, 1, pod.Metadata.Uid);
            }
            catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { }
            finally { workspace.Delete(recursive: true); }
        }
    }
}

public sealed class LiveKubernetesFactAttribute : FactAttribute
{
    public LiveKubernetesFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KubernetesPodStopConfirmationTests.KubeconfigVariable)))
            Skip = $"Set {KubernetesPodStopConfirmationTests.KubeconfigVariable} to an isolated test cluster.";
    }
}
