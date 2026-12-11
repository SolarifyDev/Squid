using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>Replaces machine policy <see cref="Id"/> with <see cref="MachinePolicy"/>; an id in it is ignored, so the URL names the policy edited.</summary>
[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Replace a machine policy.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateMachinePolicyCommand : ICommand, ISpaceAssignable
{
    [ResourceScope(ResourceKind.MachinePolicy)]
    public int Id { get; set; }
    public MachinePolicyDto MachinePolicy { get; set; }
    int? ISpaceScoped.SpaceId => MachinePolicy?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (MachinePolicy != null) MachinePolicy.SpaceId = spaceId; }
}

public class UpdateMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
