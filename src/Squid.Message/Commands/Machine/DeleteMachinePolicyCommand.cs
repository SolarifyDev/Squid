using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineDelete)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
public class DeleteMachinePolicyCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int Id { get; set; }
}

public class DeleteMachinePolicyResponse : SquidResponse
{
}
