using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[SpaceLevelResource("names its environments by name; the registration service checks them against the caller's scope as it resolves them, before anything is written")]
[MessageSummary("Register a Kubernetes agent target.")]
[ChangeRisk(ChangeRisk.High)]
public class RegisterKubernetesAgentCommand : ICommand, ISpaceScoped, IMachinePolicyScoped, IEnrollableRegistration
{
    CommunicationStyle IEnrollableRegistration.Style => CommunicationStyle.KubernetesAgent;
    string IEnrollableRegistration.Uri => null;
    bool IEnrollableRegistration.RenewsCertificateOnStart => true;
    public string MachineName { get; set; }
    public string Thumbprint { get; set; }
    public string SubscriptionId { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Roles { get; set; }
    public string Environments { get; set; }
    public string Namespace { get; set; } = "default";
    public string AgentVersion { get; set; }
    public string ReleaseName { get; set; }
    public string HelmNamespace { get; set; }
    public string ChartRef { get; set; }
    [ResourceScopeExempt("the registration service refuses a policy of another space than the machine's; with none named the machine gets its space's default policy")]
    public int? MachinePolicyId { get; set; }
}

public class RegisterMachineResponse : SquidResponse<RegisterMachineResponseData>
{
}

public class RegisterMachineResponseData
{
    public int MachineId { get; set; }
    public string ServerThumbprint { get; set; }
    public string SubscriptionUri { get; set; }
}
