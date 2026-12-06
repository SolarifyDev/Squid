using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Get package and storage totals of the built-in feed of the current space.")]
public class GetBuiltInRepositorySummaryRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetBuiltInRepositorySummaryResponse : SquidResponse<GetBuiltInRepositorySummaryResponseData>
{
}

public class GetBuiltInRepositorySummaryResponseData
{
    public int FeedId { get; set; }

    public int PackageCount { get; set; }

    public int VersionCount { get; set; }

    public long TotalSizeBytes { get; set; }

    /// <summary>The store new pushes go to: the feed's own, or the default one. Null when there is none.</summary>
    public int? StoreId { get; set; }

    public string StoreName { get; set; }

    public string StoreLocation { get; set; }

    public List<string> StoreWarnings { get; set; } = new();
}
