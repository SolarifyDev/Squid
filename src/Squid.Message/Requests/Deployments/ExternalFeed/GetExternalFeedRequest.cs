using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ExternalFeed;

/// <summary>One feed of the request space; a feed of another space, or none, is not found. The password is never returned, only whether one is stored.</summary>
[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Get a package feed of the current space.")]
public class GetExternalFeedRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public int Id { get; set; }
}

public class GetExternalFeedResponse : SquidResponse<ExternalFeedDto>
{
}
