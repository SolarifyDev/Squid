using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineDelete)]
[MessageSummary("Delete a machine policy.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteMachinePolicyCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.MachinePolicy)]
    public int Id { get; set; }
}

public class DeleteMachinePolicyResponse : SquidResponse
{
}
