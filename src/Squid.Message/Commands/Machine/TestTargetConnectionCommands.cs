using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>
/// Tests the connection of a brand-new Kubernetes API target that is not saved yet: the same fields as registering one.
/// Runs the real health check against the cluster and records nothing.
/// </summary>
[RequiresPermission(Permission.MachineCreate)]
[MessageSummary("Test the connection of an unsaved Kubernetes API target.")]
[ChangeRisk(ChangeRisk.High)]
public class TestKubernetesApiConnectionCommand : ICommand, ISpaceScoped, IKubernetesApiConnectionSettings
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    [ResourceScope(ResourceKind.Environment)]
    public List<int> EnvironmentIds { get; set; }

    public string ClusterUrl { get; set; }
    public string Namespace { get; set; } = "default";
    public bool SkipTlsVerification { get; set; }
    public bool UsePodServiceAccount { get; set; }
    public KubernetesApiEndpointProviderType ProviderType { get; set; }
    public string ProviderConfig { get; set; }
    public KubernetesApiEndpointProxyConfig Proxy { get; set; }
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}

/// <summary>
/// Tests unsaved edits of a saved Kubernetes API target: the same connection fields as the new-target draft, applied over
/// the stored target the way saving the edit would (a proxy password or account the form leaves out comes from the saved
/// target). Runs the real health check and records nothing. Environments left out are the saved target's.
/// </summary>
[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Test unsaved edits to a Kubernetes API target's connection.")]
[ChangeRisk(ChangeRisk.High)]
public record TestMachineConnectionDraftCommand : ICommand, ISpaceScoped, IKubernetesApiConnectionSettings
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    [ResourceScope(ResourceKind.Machine)]
    public int MachineId { get; set; }
    [ResourceScope(ResourceKind.Environment)]
    public List<int> EnvironmentIds { get; set; }

    public string ClusterUrl { get; set; }
    public string Namespace { get; set; } = "default";
    public bool SkipTlsVerification { get; set; }
    public bool UsePodServiceAccount { get; set; }
    public KubernetesApiEndpointProviderType ProviderType { get; set; }
    public string ProviderConfig { get; set; }
    public KubernetesApiEndpointProxyConfig Proxy { get; set; }
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}

/// <summary>Tests the connection of a saved target: the same check as its manual health check, which it records.</summary>
[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Test the connection of a saved machine.")]
[ChangeRisk(ChangeRisk.High)]
public class TestMachineConnectionCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Machine)]
    public int MachineId { get; set; }
}

public class TestConnectionResponse : SquidResponse<ConnectionTestResult>
{
}

// One response type per command, each the shared envelope with no members of its own: the JSON is the same, and every action's 200 type
// names the one message that produces it.
public class TestKubernetesApiConnectionResponse : TestConnectionResponse
{
}

public class TestMachineConnectionDraftResponse : TestConnectionResponse
{
}

public class TestMachineConnectionResponse : TestConnectionResponse
{
}
