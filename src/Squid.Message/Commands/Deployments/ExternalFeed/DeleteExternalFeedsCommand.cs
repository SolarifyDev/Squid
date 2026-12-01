using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
public class DeleteExternalFeedsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [FromRouteValue("id")]
    public List<int> Ids { get; set; }
}

public class DeleteExternalFeedsResponse : SquidResponse<DeleteExternalFeedsResponseData>
{
}

public class DeleteExternalFeedsResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
