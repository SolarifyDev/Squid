using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>Deletes one stored version of a built-in feed package. Refused (409) while a release selects the version.</summary>
[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Delete a stored version of a built-in feed package.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteBuiltInPackageVersionCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    public string PackageId { get; set; }

    public string Version { get; set; }
}

public class DeleteBuiltInPackageVersionResponse : SquidResponse<DeleteBuiltInPackageVersionResponseData>
{
}

public class DeleteBuiltInPackageVersionResponseData
{
    public bool Deleted { get; set; }
}
