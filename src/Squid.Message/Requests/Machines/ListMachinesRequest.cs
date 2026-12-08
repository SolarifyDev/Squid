using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

/// <summary>One page of the request space's machines, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the machines of the current space.")]
public class ListMachinesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListMachinesResponse : SquidResponse<PagedResult<MachineDto>>
{
}
