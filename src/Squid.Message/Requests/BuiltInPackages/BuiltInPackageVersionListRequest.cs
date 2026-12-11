using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

/// <summary>One page of the stored versions of a package of the request space's built-in feed, newest version first, each with the releases that select it.</summary>
[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("List the stored versions of a built-in feed package.")]
public class BuiltInPackageVersionListRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public string PackageId { get; set; }
}

public class BuiltInPackageVersionListResponse : SquidResponse<PagedResult<BuiltInPackageVersionDto>>
{
}
