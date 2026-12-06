using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Spaces;
using Squid.Message.Response;

namespace Squid.Message.Requests.Spaces;

[RequiresPermission(Permission.SpaceView)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Get the managers of a space.")]
public class GetSpaceManagersRequest : IRequest
{
    [LocatesSpace]
    public int SpaceId { get; set; }
}

public class GetSpaceManagersResponse : SquidResponse<SpaceManagersDto>
{
}
