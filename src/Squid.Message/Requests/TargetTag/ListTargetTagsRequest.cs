using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.TargetTag;
using Squid.Message.Response;

namespace Squid.Message.Requests.TargetTag;

[RequiresPermission(Permission.MachineView)]
public class ListTargetTagsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListTargetTagsResponse : SquidResponse<PagedResult<TargetTagDto>>
{
}
