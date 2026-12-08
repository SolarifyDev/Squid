using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[MessageSummary("Register a Kubernetes API target.")]
[ChangeRisk(ChangeRisk.High)]
public class RegisterKubernetesApiCommand : ICommand, ISpaceScoped, IMachinePolicyScoped, IKubernetesApiConnectionSettings
{
    [ResourceScopeExempt("the registration service refuses a policy of another space than the machine's; with none named the machine gets its space's default policy")]
    public int? MachinePolicyId { get; set; }
    public string MachineName { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public List<string> Roles { get; set; }
    [ResourceScope(ResourceKind.Environment)]
    public List<int> EnvironmentIds { get; set; }

    // Endpoint
    public string ClusterUrl { get; set; }
    public string Namespace { get; set; } = "default";
    public bool SkipTlsVerification { get; set; }

    // Provider
    public KubernetesApiEndpointProviderType ProviderType { get; set; }
    public string ProviderConfig { get; set; }

    // Authenticate with the service account of the pod Squid runs in, instead of an account
    public bool UsePodServiceAccount { get; set; }

    // Proxy (optional) — the HTTP proxy kubectl reaches the cluster through
    public KubernetesApiEndpointProxyConfig Proxy { get; set; }

    // Resources — at least one required unless UsePodServiceAccount
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}
