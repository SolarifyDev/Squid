using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[SpaceLevelResource("names its environments by name; the registration service checks them against the caller's scope as it resolves them, before anything is written")]
[MessageSummary("Register a listening Tentacle target.")]
[ChangeRisk(ChangeRisk.High)]
public class RegisterTentacleListeningCommand : ICommand, ISpaceScoped, IMachinePolicyScoped, IEnrollableRegistration
{
    CommunicationStyle IEnrollableRegistration.Style => CommunicationStyle.TentacleListening;
    string IEnrollableRegistration.SubscriptionId => null;
    bool IEnrollableRegistration.RenewsCertificateOnStart => false;
    public string MachineName { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Roles { get; set; }
    public string Environments { get; set; }
    public string Uri { get; set; }
    public string Thumbprint { get; set; }
    public string AgentVersion { get; set; }
    [ResourceScopeExempt("the registration service refuses a policy of another space than the machine's; with none named the machine gets its space's default policy")]
    public int? MachinePolicyId { get; set; }
}
