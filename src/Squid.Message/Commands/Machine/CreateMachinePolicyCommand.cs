using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>Creates a machine policy from <see cref="MachinePolicy"/>; an id in it is ignored, so a create never edits an existing policy.</summary>
[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
public class CreateMachinePolicyCommand : ICommand, ISpaceScoped
{
    public MachinePolicyDto MachinePolicy { get; set; }
    int? ISpaceScoped.SpaceId => MachinePolicy?.SpaceId;
}

public class CreateMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
