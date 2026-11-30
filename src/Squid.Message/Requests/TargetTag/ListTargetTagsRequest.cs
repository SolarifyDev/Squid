using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.TargetTag;
using Squid.Message.Response;

namespace Squid.Message.Requests.TargetTag;

[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
public class ListTargetTagsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListTargetTagsResponse : SquidResponse<PagedResult<TargetTagDto>>
{
}
