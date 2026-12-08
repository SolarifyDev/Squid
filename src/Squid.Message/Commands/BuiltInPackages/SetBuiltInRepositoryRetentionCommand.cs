using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Requests.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>Sets how long the space's built-in feed keeps package versions. <see cref="Days"/> is required (1 to 3650) unless <see cref="KeepForever"/> is set.</summary>
[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Set how long the built-in feed of the current space keeps package versions.")]
[ChangeRisk(ChangeRisk.Medium)]
public class SetBuiltInRepositoryRetentionCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    public bool KeepForever { get; set; }

    public int? Days { get; set; }
}

/// <summary>The settings as they are after the change.</summary>
public class SetBuiltInRepositoryRetentionResponse : SquidResponse<GetBuiltInRepositoryRetentionResponseData>
{
}
