using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Spaces;
using Squid.Message.Response;

namespace Squid.Message.Requests.Spaces;

/// <summary>One page of the spaces, in id order.</summary>
[RequiresPermission(Permission.SpaceView)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("List the spaces.")]
public class ListSpacesRequest : PagedRequest, IRequest
{
}

public class ListSpacesResponse : SquidResponse<PagedResult<SpaceDto>>
{
}
