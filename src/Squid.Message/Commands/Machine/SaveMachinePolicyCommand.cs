using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("Create or update a machine policy.")]
[ChangeRisk(ChangeRisk.Medium)]
public class SaveMachinePolicyCommand : ICommand, ISpaceScoped
{
    public MachinePolicyDto MachinePolicy { get; set; }
    int? ISpaceScoped.SpaceId => MachinePolicy?.SpaceId;
}

public class SaveMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
