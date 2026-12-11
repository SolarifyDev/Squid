using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.PackageVersioning;
using Squid.Message.Response;

namespace Squid.Message.Requests.PackageVersioning;

[RequiresPermission(Permission.FeedView)]
[MessageSummary("List the package version rules of a feed.")]
public class ListPackageVersionRulesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.ExternalFeed)]
    public int FeedId { get; set; }
}

public class ListPackageVersionRulesResponse : SquidResponse<ListPackageVersionRulesResponseData>
{
}

public class ListPackageVersionRulesResponseData
{
    public List<PackageVersionRuleDto> Rules { get; set; }
}
