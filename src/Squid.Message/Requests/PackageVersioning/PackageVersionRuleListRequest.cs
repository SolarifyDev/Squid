using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.PackageVersioning;
using Squid.Message.Response;

namespace Squid.Message.Requests.PackageVersioning;

/// <summary>One page of the packages of a feed of the request space that have a rule of their own, ordered by package id. A feed of another space is not found.</summary>
[RequiresPermission(Permission.FeedView)]
[MessageSummary("List the packages of a feed that have their own version rule.")]
public class PackageVersionRuleListRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.ExternalFeed)]
    public int FeedId { get; set; }
}

public class PackageVersionRuleListResponse : SquidResponse<PagedResult<PackageVersionRuleDto>>
{
}
