using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>Creates a machine policy from <see cref="MachinePolicy"/>; an id in it is ignored, so a create never edits an existing policy.</summary>
[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Create a machine policy.")]
[ChangeRisk(ChangeRisk.Medium)]
public class CreateMachinePolicyCommand : ICommand, ISpaceAssignable
{
    public MachinePolicyDto MachinePolicy { get; set; }
    int? ISpaceScoped.SpaceId => MachinePolicy?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (MachinePolicy != null) MachinePolicy.SpaceId = spaceId; }
}

public class CreateMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
