using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.PackageVersioning;
using Squid.Message.Response;

namespace Squid.Message.Commands.PackageVersioning;

[RequiresPermission(Permission.FeedEdit)]
[MessageSummary("Set the version rule of a package in a feed.")]
[ChangeRisk(ChangeRisk.Medium)]
public class SetPackageVersionRuleCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    [ResourceScope(ResourceKind.ExternalFeed)]
    public int FeedId { get; set; }

    public string PackageId { get; set; }

    public string VersionTemplate { get; set; }
}

public class SetPackageVersionRuleResponse : SquidResponse<PackageVersionRuleDto>
{
}
