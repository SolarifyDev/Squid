using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.TargetTag;
using Squid.Message.Response;

namespace Squid.Message.Requests.TargetTag;

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("List the target tags of the current space.")]
public class GetTargetTagsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetTargetTagsResponse : SquidResponse<GetTargetTagsResponseData>
{
}

public class GetTargetTagsResponseData
{
    public List<TargetTagDto> TargetTags { get; set; }
}
