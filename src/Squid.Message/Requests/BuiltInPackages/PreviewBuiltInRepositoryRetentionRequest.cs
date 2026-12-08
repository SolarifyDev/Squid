using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

/// <summary>What a retention run keeping <see cref="Days"/> days would delete right now.</summary>
[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Preview which package versions a built-in feed retention run would delete.")]
public class PreviewBuiltInRepositoryRetentionRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public int Days { get; set; }
}

public class PreviewBuiltInRepositoryRetentionResponse : SquidResponse<PreviewBuiltInRepositoryRetentionResponseData>
{
}

public class PreviewBuiltInRepositoryRetentionResponseData
{
    public int VersionCount { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>How many different packages lose at least one version.</summary>
    public int PackageCount { get; set; }
}
