using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("List the packages in the built-in feed of the current space.")]
public class ListBuiltInPackagesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>Only packages whose id contains this text (ignoring case).</summary>
    public string Filter { get; set; }

    /// <summary>The page size, at most 500 (<c>BuiltInFeed.MaxPackagePageSize</c>).</summary>
    public int Take { get; set; } = 30;

    /// <summary>How many packages (ordered by id) to leave out before the page starts.</summary>
    public int Skip { get; set; }
}

public class ListBuiltInPackagesResponse : SquidResponse<ListBuiltInPackagesResponseData>
{
}

public class ListBuiltInPackagesResponseData
{
    public int FeedId { get; set; }

    public List<BuiltInPackageDto> Packages { get; set; }

    /// <summary>How many packages match the filter, whatever the page.</summary>
    public int TotalCount { get; set; }
}
