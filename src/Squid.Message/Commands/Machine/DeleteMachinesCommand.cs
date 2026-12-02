using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineDelete)]
[MessageSummary("Delete machines from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteMachinesCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Machine)]
    [FromRouteValue("id")]
    public List<int> Ids { get; set; }
}

public class DeleteMachinesResponse : SquidResponse<DeleteMachinesResponseData>
{
}

public class DeleteMachinesResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
