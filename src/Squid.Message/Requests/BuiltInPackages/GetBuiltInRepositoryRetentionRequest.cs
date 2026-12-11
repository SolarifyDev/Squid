using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.BuiltInPackages;

[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Get the retention setting of the built-in feed of the current space.")]
public class GetBuiltInRepositoryRetentionRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetBuiltInRepositoryRetentionResponse : SquidResponse<GetBuiltInRepositoryRetentionResponseData>
{
}

public class GetBuiltInRepositoryRetentionResponseData
{
    /// <summary>True (the default) when nothing is ever deleted automatically.</summary>
    public bool KeepForever { get; set; }

    /// <summary>Null while <see cref="KeepForever"/> is set.</summary>
    public int? Days { get; set; }

    public DateTimeOffset? LastRunDate { get; set; }

    public int? LastRunDeletedCount { get; set; }
}
