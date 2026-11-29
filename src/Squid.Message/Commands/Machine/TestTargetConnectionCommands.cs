using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>
/// Tests the connection of a Kubernetes API target that is not saved yet: the same fields as registering one. Runs the
/// real health check against the cluster and records nothing. With <see cref="MachineId"/> (an edit form testing its
/// unsaved changes) the draft is applied over that saved target the way saving the edit would, so a proxy password the
/// form leaves out comes from the saved target.
/// </summary>
[RequiresPermission(Permission.MachineCreate)]
public class TestKubernetesApiConnectionCommand : ICommand, ISpaceScoped, IKubernetesApiConnectionSettings
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public int? MachineId { get; set; }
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
public class TestMachineConnectionCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int MachineId { get; set; }
}

public class TestConnectionResponse : SquidResponse<ConnectionTestResult>
{
}
