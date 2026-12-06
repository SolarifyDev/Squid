using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[SeeAlso(ResourceTypeHints.DescribeFeeds)]
[MessageSummary("Create a package feed in the current space.")]
[ChangeRisk(ChangeRisk.Medium)]
public class CreateExternalFeedCommand : ICommand, ISpaceScoped
{
    [ResourceTypeDiscriminator(ResourceTypeKinds.Feeds)] public string FeedType { get; set; }

    [ShapedByResourceType] public Dictionary<string, string> Properties { get; set; }

    public string FeedUri { get; set; }

    public string Username { get; set; }
    
    [SecretField] public string Password { get; set; }

    public string Name { get; set; }

    public string Slug { get; set; }

    public List<string> PackageAcquisitionLocationOptions { get; set; }

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
}

public class CreateExternalFeedResponse : SquidResponse<CreateExternalFeedResponseData>, IHasWarnings
{
    /// <summary>What the request does not match in its type's catalog entry (an unknown type or field, a missing required one). Null when nothing; an AI agent's request is refused instead.</summary>
    [JsonPropertyName("warnings")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}

public class CreateExternalFeedResponseData
{
    public ExternalFeedDto ExternalFeed { get; set; }
} 