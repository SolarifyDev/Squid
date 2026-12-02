using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Message.Requests.Machines;

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the machines of the current space.")]
public class GetMachinesRequest : IPaginatedRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int PageIndex { get; set; } = 1;

    public int PageSize { get; set; } = 20;
}

public class GetMachinesResponse : SquidResponse<GetMachinesResponseData>
{
}

public class GetMachinesResponseData
{
    public int Count { get; set; }

    public List<MachineDto> Machines { get; set; }
}
