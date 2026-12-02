using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Spaces;
using Squid.Message.Response;

namespace Squid.Message.Requests.Spaces;

[RequiresPermission(Permission.SpaceView)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("List the spaces.")]
public class GetSpacesRequest : IRequest
{
}

public class GetSpacesResponse : SquidResponse<List<SpaceDto>>
{
}
