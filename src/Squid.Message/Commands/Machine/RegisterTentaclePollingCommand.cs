using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[SpaceLevelResource("names its environments by name; the registration service checks them against the caller's scope as it resolves them, before anything is written")]
[MessageSummary("Register a polling Tentacle target.")]
[ChangeRisk(ChangeRisk.High)]
public class RegisterTentaclePollingCommand : ICommand, ISpaceScoped, IMachinePolicyScoped
{
    public string MachineName { get; set; }
    public string Thumbprint { get; set; }
    public string SubscriptionId { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Roles { get; set; }
    public string Environments { get; set; }
    public string AgentVersion { get; set; }
    [ResourceScopeExempt("machine policies have been listed to, and assigned from, every space; narrowing them needs a data migration decision")]
    public int? MachinePolicyId { get; set; }
}
