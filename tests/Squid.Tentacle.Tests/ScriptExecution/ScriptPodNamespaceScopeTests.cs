using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using k8s.Models;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.Tests.Health;

namespace Squid.Tentacle.Tests.ScriptExecution;

/// <summary>
/// Fidelity tier: MEDIUM-MOCK — the real <see cref="ScriptPodService"/> over a mocked Kubernetes API. Pins the assumption behind the Helm chart's
/// namespaced Tentacle RBAC (deploy/helm/kubernetes-agent: a Role in the release namespace, not a ClusterRole): the Tentacle only ever touches its
/// own namespace, even when the deployment targets another one (TargetNamespace only shapes the kubectl context inside the script). If this test
/// goes red the chart's Role must grow before the code ships, or script pods in the new namespace will be Forbidden.
/// </summary>
[Collection(TentacleMetricsCollection.Name)]
public class ScriptPodNamespaceScopeTests : IDisposable
{
    private const string TentacleNamespace = "agent-ns";
    private const string TargetNamespace = "some-other-target-ns";

    private readonly Mock<IKubernetesPodOperations> _ops = new();
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"squid-pod-nsscope-{Guid.NewGuid():N}");

    public ScriptPodNamespaceScopeTests()
    {
        DiskSpaceChecker.Enabled = false;
        Directory.CreateDirectory(_workspace);

        _ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>())).Returns((V1Pod pod, string ns) => pod);
        _ops.Setup(o => o.ListPods(It.IsAny<string>(), It.IsAny<string>())).Returns(new V1PodList { Items = new List<V1Pod>() });
        _ops.Setup(o => o.ReadPodLog(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>())).Returns(() => new MemoryStream());
        _ops.Setup(o => o.ReadPodStatus(It.IsAny<string>(), It.IsAny<string>())).Returns(new V1Pod { Status = new V1PodStatus { Phase = "Running" } });
    }

    [Fact]
    public void StartScript_TargetNamespaceDiffersFromTheAgentNamespace_EveryKubernetesCallStaysInTheAgentNamespace()
    {
        var service = NewService();
        var command = new StartScriptCommandV2 { ScriptTicket = new ScriptTicket(Guid.NewGuid().ToString("N")), ScriptBody = "echo hi", TargetNamespace = TargetNamespace };

        service.StartScript(command);

        _ops.Verify(o => o.CreatePod(It.IsAny<V1Pod>(), TentacleNamespace), Times.Once, "the script pod must be created in the agent namespace");
        NamespaceArgumentsOfAllCalls().ShouldNotContain(TargetNamespace, "the Helm Role only covers the release namespace");
        NamespaceArgumentsOfAllCalls().ShouldContain(TentacleNamespace);
    }

    private List<string> NamespaceArgumentsOfAllCalls()
        => _ops.Invocations.SelectMany(i => i.Arguments.OfType<string>()).Concat(_ops.Invocations.SelectMany(i => i.Arguments.OfType<V1Pod>().Select(p => p.Metadata.NamespaceProperty ?? ""))).ToList();

    private ScriptPodService NewService()
    {
        var tentacle = new TentacleSettings { WorkspacePath = _workspace };
        var kubernetes = new KubernetesSettings
        {
            TentacleNamespace = TentacleNamespace,
            ScriptPodImage = "test-image@sha256:abc123def456789012345678901234567890123456789012345678901234aa77",
            ScriptPodServiceAccount = "test-sa",
            ScriptPodTimeoutSeconds = 60,
            ScriptPodCpuRequest = "25m",
            ScriptPodMemoryRequest = "100Mi",
            ScriptPodCpuLimit = "500m",
            ScriptPodMemoryLimit = "512Mi",
            PvcClaimName = "test-pvc"
        };

        return new ScriptPodService(tentacle, kubernetes, new KubernetesPodManager(_ops.Object, kubernetes));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); } catch { }
    }
}
