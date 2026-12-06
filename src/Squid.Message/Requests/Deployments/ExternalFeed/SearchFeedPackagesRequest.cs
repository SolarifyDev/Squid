using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedView)]
[MessageSummary("Search the packages in a feed.")]
public class SearchFeedPackagesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.ExternalFeed)]
    public int FeedId { get; set; }
    public string Query { get; set; }
    public int Take { get; set; } = 20;
}

public class SearchFeedPackagesResponse : SquidResponse<SearchFeedPackagesResponseData>
{
}

public class SearchFeedPackagesResponseData
{
    public List<string> Packages { get; set; }
}
