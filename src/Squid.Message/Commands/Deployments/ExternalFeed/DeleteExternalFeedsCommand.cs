using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedEdit)]
[MessageSummary("Delete package feeds from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteExternalFeedsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.ExternalFeed)]
    public List<int> Ids { get; set; }
}

public class DeleteExternalFeedsResponse : SquidResponse<DeleteExternalFeedsResponseData>
{
}

public class DeleteExternalFeedsResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
