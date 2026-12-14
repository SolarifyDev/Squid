using k8s;
using k8s.Models;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Constants;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.V2;
using Squid.Tentacle.Tests.Health;

namespace Squid.Tentacle.Tests.Kubernetes.Integration;

[Collection(TentacleMetricsCollection.Name)]
public sealed class KubernetesPodStopConfirmationTests
{
    internal const string KubeconfigVariable = "SQUID_POD_STOP_E2E_KUBECONFIG";
    private const string Namespace = "default";

    [LiveKubernetesFact]
    public async Task CreateArrivingAfterStopConfirmation_CannotStartAndIsRetired()
    {
        using var client = new k8s.Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(
            Environment.GetEnvironmentVariable(KubeconfigVariable)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var workspace = Directory.CreateTempSubdirectory("squid-late-create-");
        var ns = "squid-stop-" + ticket.TaskId[..12];
        await client.CoreV1.CreateNamespaceAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } },
            cancellationToken: deadline.Token);

        var settings = new KubernetesSettings { TentacleNamespace = ns, ReleaseName = ns, ScriptPodServiceAccount = "default" };
        var tentacle = new TentacleSettings { WorkspacePath = workspace.FullName };
        var real = new KubernetesPodOperations(client);
        var transport = new Mock<IKubernetesPodOperations>();
        V1Pod? delayed = null;
        transport.Setup(ops => ops.ListPods(ns, It.IsAny<string>()))
            .Returns((string _, string selector) => real.ListPods(ns, selector));
        transport.Setup(ops => ops.CreatePod(It.IsAny<V1Pod>(), ns))
            .Returns((V1Pod pod, string _) =>
            {
                delayed = pod;
                throw new TimeoutException("The create response was lost");
            });
        var service = new ScriptPodService(tentacle, settings, new KubernetesPodManager(transport.Object, settings));
        var manager = new KubernetesPodManager(real, settings);
        var restarted = new ScriptPodService(tentacle, settings, manager);
        var previousLimit = DiskSpaceChecker.MaxRequiredFreeBytes;
        try
        {
            DiskSpaceChecker.Configure(1024 * 1024);
            var start = new StartScriptCommand(ticket, "echo should-not-run", ScriptIsolationLevel.FullIsolation,
                TimeSpan.FromSeconds(10), ticket.TaskId, [], "1", TimeSpan.Zero);
            service.StartScript(start).State.ShouldBe(ProcessState.Pending);
            new ScriptRecoveryService().RecoverScripts(workspace.FullName, restarted, manager, restarted.IsolationMutex).ShouldBe(1);
            restarted.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeTrue();
            restarted.CancelScript(new CancelScriptCommandV2(ticket, 0)).KnownTicketStopConfirmed.ShouldBeTrue();
            restarted.MutexLocks.ContainsKey(ticket.TaskId).ShouldBeFalse();

            delayed.ShouldNotBeNull();
            // Keep the activation mount as the only dependency, so the test
            // exercises the kubelet's volume setup even without a test PVC.
            delayed.Spec.Volumes = delayed.Spec.Volumes.Where(volume => volume.ConfigMap != null).ToList();
            var activation = delayed.Spec.Volumes.ShouldHaveSingleItem();
            delayed.Spec.InitContainers = [];
            var script = delayed.Spec.Containers.Single(container => container.Name == "script");
            delayed.Spec.Containers = [new V1Container
            {
                Name = "script", Image = "nginx:stable-alpine",
                VolumeMounts = script.VolumeMounts.Where(mount => mount.Name == activation.Name).ToList()
            }];
            var pod = real.CreatePod(delayed, ns);
            while (!real.ListEvents(ns, $"involvedObject.uid={pod.Metadata.Uid}").Items
                .Any(evt => evt.Reason == "FailedMount" && evt.Message.Contains(activation.ConfigMap.Name)))
                await Task.Delay(100, deadline.Token);
            pod = real.ReadPodStatus(pod.Metadata.Name, ns);
            pod.Status.Phase.ShouldBe("Pending");
            pod.Status.ContainerStatuses?.Any(status => status.State?.Running != null || status.State?.Terminated != null)
                .ShouldNotBe(true);
            restarted.RetireBlockedScriptPod(pod, ticket.TaskId).ShouldBeTrue();
            while (real.ListPods(ns, $"squid.io/ticket-id={ticket.TaskId}").Items.Count != 0)
                await Task.Delay(100, deadline.Token);
            transport.Verify(ops => ops.ActivateScriptPod(It.IsAny<V1Pod>(), ns, It.IsAny<string>()), Times.Never);
        }
        finally
        {
            DiskSpaceChecker.Configure(previousLimit);
            foreach (var pod in real.ListPods(ns, $"squid.io/ticket-id={ticket.TaskId}").Items)
                real.RemovePodFinalizer(pod.Metadata.Name, ns, pod.Metadata.Uid, KubernetesPodManager.ScriptStopEvidenceFinalizer);
            await client.CoreV1.DeleteNamespaceAsync(ns);
            workspace.Delete(recursive: true);
        }
    }

    [LiveKubernetesFact]
    public async Task AcknowledgedPod_ActivationVolumeAllowsTheContainerToRun()
    {
        using var client = new k8s.Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(
            Environment.GetEnvironmentVariable(KubeconfigVariable)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var name = "squid-activation-" + Guid.NewGuid().ToString("N")[..12];
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var workspace = Directory.CreateTempSubdirectory("squid-normal-proof-");
        var operations = new KubernetesPodOperations(client);
        var settings = new KubernetesSettings { TentacleNamespace = Namespace };
        var service = new ScriptPodService(new TentacleSettings { WorkspacePath = workspace.FullName }, settings,
            new KubernetesPodManager(operations, settings));
        var pod = operations.CreatePod(new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = name, Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = ticket.TaskId },
                Finalizers = [KubernetesPodManager.ScriptStopEvidenceFinalizer]
            },
            Spec = new V1PodSpec
            {
                RestartPolicy = "Never",
                Containers = [new V1Container
                {
                    Name = "script", Image = "nginx:stable-alpine", Command = ["/bin/sh", "-c", "exit 0"],
                    VolumeMounts = [new V1VolumeMount { Name = "activation", MountPath = "/activation" }]
                }],
                Volumes = [new V1Volume
                {
                    Name = "activation", ConfigMap = new V1ConfigMapVolumeSource { Name = name, Optional = false }
                }]
            }
        }, Namespace);
        try
        {
            operations.ActivateScriptPod(pod, Namespace, name);
            while (true)
            {
                var phase = operations.ReadPodStatus(name, Namespace).Status?.Phase;
                if (phase == "Succeeded") break;
                phase.ShouldNotBe("Failed");
                await Task.Delay(100, deadline.Token);
            }

            var workDir = Directory.CreateDirectory(Path.Combine(workspace.FullName, ticket.TaskId)).FullName;
            service.RestoreActiveScript(new ScriptPodContext(ticket.TaskId, name, workDir, ""), null);
            service.CompleteScript(new CompleteScriptCommand(ticket, 0)).ExitCode.ShouldBe(0);
            await WaitForActivationCollection(client, name, deadline.Token);
        }
        finally
        {
            try
            {
                operations.RemovePodFinalizer(name, Namespace, pod.Metadata.Uid, KubernetesPodManager.ScriptStopEvidenceFinalizer);
                operations.DeletePod(name, Namespace, 0, pod.Metadata.Uid);
            }
            catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { }
            finally { workspace.Delete(recursive: true); }
        }
    }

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

            operations.ActivateScriptPod(pending, Namespace, podName);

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
            await WaitForActivationCollection(client, podName, deadline.Token);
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

            operations.ActivateScriptPod(created, Namespace, podName);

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
            await WaitForActivationCollection(client, podName, deadline.Token);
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

    private static async Task WaitForActivationCollection(IKubernetes client, string name, CancellationToken cancellationToken)
    {
        while ((await client.CoreV1.ListNamespacedConfigMapAsync(Namespace, fieldSelector: $"metadata.name={name}",
                   cancellationToken: cancellationToken)).Items.Count != 0)
            await Task.Delay(200, cancellationToken);

        (await client.CoreV1.ListNamespacedPodAsync(Namespace, fieldSelector: $"metadata.name={name}",
            cancellationToken: cancellationToken)).Items.ShouldBeEmpty();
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
