using System;
using System.Linq;
using k8s.Models;
using Squid.Tentacle.Kubernetes;

namespace Squid.Tentacle.Tests.ScriptExecution;

internal static class ScriptPodStopTestApi
{
    // The fake kubelet reports termination on the status read following DeletePod.
    // A test that needs the pod to keep running can supply acknowledgeTermination.
    internal static void SetupTermination(this Mock<IKubernetesPodOperations> ops, string phase = "Running",
        Func<bool>? acknowledgeTermination = null)
    {
        ops.Setup(o => o.RemovePodFinalizer(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            KubernetesPodManager.ScriptStopEvidenceFinalizer)).Returns(true);
        ops.Setup(o => o.ReadPodStatus(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string name, string _) => ops.ReadScriptPod(name, phase, acknowledgeTermination?.Invoke() ?? true));
    }

    internal static void SetupPendingUntilDeleted(this Mock<IKubernetesPodOperations> ops, string podName, string ns)
    {
        var finalizerRemoved = false;
        ops.Setup(o => o.RemovePodFinalizer(podName, ns, "uid-" + podName, KubernetesPodManager.ScriptStopEvidenceFinalizer))
            .Returns(() => finalizerRemoved = true);
        ops.Setup(o => o.ReadPodStatus(podName, ns)).Returns(() =>
        {
            var pod = ops.ReadScriptPod(podName, "Pending");
            if (finalizerRemoved) pod.Metadata.Finalizers = [];
            return pod;
        });
    }

    internal static V1Pod ReadScriptPod(this Mock<IKubernetesPodOperations> ops, string name, string phase,
        bool acknowledgeTermination = true)
    {
        var pod = ops.Invocations
            .Where(call => call.Method.Name == nameof(IKubernetesPodOperations.CreatePod))
            .Select(call => (V1Pod)call.Arguments[0])
            .LastOrDefault(candidate => candidate.Metadata.Name == name);
        var deleting = ops.Invocations.Any(call => call.Method.Name == nameof(IKubernetesPodOperations.DeletePod)
            && (string)call.Arguments[0] == name);
        if (pod?.Metadata != null)
        {
            pod.Metadata.Uid ??= "uid-" + name;
            pod.Metadata.ResourceVersion ??= "1";
        }

        return new V1Pod
        {
            Metadata = pod == null ? null : new V1ObjectMeta
            {
                Name = name, Uid = pod.Metadata.Uid, ResourceVersion = pod.Metadata.ResourceVersion,
                Labels = pod.Metadata.Labels, Finalizers = pod.Metadata.Finalizers,
                DeletionTimestamp = deleting ? DateTime.UtcNow : null
            },
            Spec = pod?.Spec,
            Status = new V1PodStatus { Phase = deleting && acknowledgeTermination ? "Succeeded" : phase }
        };
    }
}
