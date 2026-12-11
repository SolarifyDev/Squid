using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>
/// Update a machine's metadata and/or endpoint-specific fields.
///
/// <para><b>Style-specific fields are routed server-side to the correct
/// update strategy</b> (Round-6 R6-F): sending <c>ClusterUrl</c> to a
/// TentaclePolling machine, for instance, throws
/// <c>MachineEndpointUpdateNotApplicableException</c> (HTTP 400) rather
/// than silently corrupting the endpoint JSON — a bug that persisted
/// through 5 rounds of audit on the upgrade module because the update
/// path had not been systematically scanned.</para>
///
/// <para>Common fields apply to every style: Name, IsDisabled, Roles,
/// EnvironmentIds, MachinePolicyId. Style-specific fields only apply
/// when the machine is of the matching style.</para>
/// </summary>
[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Update a machine's details and connection settings.")]
[ChangeRisk(ChangeRisk.High)]
public class UpdateMachineCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Machine)]
    [FromRouteValue("id")]
    public int MachineId { get; set; }

    // ── Common (any style) ──────────────────────────────────────────────

    public string Name { get; set; }

    public bool? IsDisabled { get; set; }

    public List<string> Roles { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    public List<int> EnvironmentIds { get; set; }

    [ResourceScopeExempt("the machine service refuses a policy that is not of the machine's own space, the way a reference to another space reads as missing; a policy the machine already holds keeps saving")]
    public int? MachinePolicyId { get; set; }

    // ── KubernetesApi endpoint ──────────────────────────────────────────

    public string ClusterUrl { get; set; }

    /// <summary>Shared with KubernetesAgent.</summary>
    public string Namespace { get; set; }

    public bool? SkipTlsVerification { get; set; }

    public KubernetesApiEndpointProviderType? ProviderType { get; set; }

    public string ProviderConfig { get; set; }

    /// <summary>
    /// The HTTP proxy kubectl reaches the cluster through. Fields left null keep their stored value, and a password
    /// left null or empty keeps the stored password; an empty <c>Host</c> removes the proxy.
    /// </summary>
    public KubernetesApiEndpointProxyConfig Proxy { get; set; }

    /// <summary>Authenticate with the service account of the pod Squid runs in, instead of an account. Null keeps the stored value.</summary>
    public bool? UsePodServiceAccount { get; set; }

    // ── KubernetesAgent endpoint ────────────────────────────────────────
    // (SubscriptionId + Thumbprint are shared with TentaclePolling; Namespace shared above)

    public string ReleaseName { get; set; }

    public string HelmNamespace { get; set; }

    public string ChartRef { get; set; }

    // ── TentaclePolling + KubernetesAgent shared agent-identity fields ──

    public string SubscriptionId { get; set; }

    /// <summary>Shared with TentacleListening + KubernetesAgent.</summary>
    public string Thumbprint { get; set; }

    // ── TentacleListening endpoint ──────────────────────────────────────
    // (Thumbprint shared above)

    public string Uri { get; set; }

    public int? ProxyId { get; set; }

    // ── OpenClaw endpoint ───────────────────────────────────────────────

    public string BaseUrl { get; set; }

    [SecretField] public string InlineGatewayToken { get; set; }

    [SecretField] public string InlineHooksToken { get; set; }

    // ── SSH endpoint ────────────────────────────────────────────────────

    public string Host { get; set; }

    public int? Port { get; set; }

    public string Fingerprint { get; set; }

    public string RemoteWorkingDirectory { get; set; }

    public SshProxyType? ProxyType { get; set; }

    public string ProxyHost { get; set; }

    public int? ProxyPort { get; set; }

    public string ProxyUsername { get; set; }

    [SecretField] public string ProxyPassword { get; set; }

    // ── Shared across endpoints that support it (K8sApi / OpenClaw / SSH) ──

    public List<EndpointResourceReference> ResourceReferences { get; set; }
}

public class UpdateMachineResponse : SquidResponse<MachineDto>
{
}
