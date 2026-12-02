using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ExternalFeed;

/// <summary>One page of the request space's feeds, the built-in feed included, ordered by id. Passwords are never returned, only whether one is stored.</summary>
[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("List the package feeds of the current space.")]
public class ExternalFeedListRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ExternalFeedListResponse : SquidResponse<PagedResult<ExternalFeedDto>>
{
}
