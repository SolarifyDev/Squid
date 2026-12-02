using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>Replaces machine policy <see cref="Id"/> with <see cref="MachinePolicy"/>; an id in it is ignored, so the URL names the policy edited.</summary>
[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("Replace a machine policy.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateMachinePolicyCommand : ICommand, ISpaceScoped
{
    public int Id { get; set; }
    public MachinePolicyDto MachinePolicy { get; set; }
    int? ISpaceScoped.SpaceId => MachinePolicy?.SpaceId;
}

public class UpdateMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
