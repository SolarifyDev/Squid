using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

/// <summary>One page of the packages of the request space's built-in feed, ordered by package id.</summary>
[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("List the packages in the built-in feed of the current space.")]
public class BuiltInPackageListRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>Only packages whose id contains this text (ignoring case).</summary>
    public string Filter { get; set; }
}

public class BuiltInPackageListResponse : SquidResponse<PagedResult<BuiltInPackageDto>>
{
}
