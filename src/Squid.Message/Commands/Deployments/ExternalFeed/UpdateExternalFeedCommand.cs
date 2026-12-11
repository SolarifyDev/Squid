using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedEdit)]
[SeeAlso(ResourceTypeHints.DescribeFeeds)]
[MessageSummary("Update a package feed.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateExternalFeedCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.ExternalFeed)]
    public int Id { get; set; }

    [ResourceTypeDiscriminator(ResourceTypeKinds.Feeds, Edit = true)] public string FeedType { get; set; }

    [ShapedByResourceType] public Dictionary<string, string> Properties { get; set; }

    public string FeedUri { get; set; }

    public string Username { get; set; }
    
    [SecretField] public string PasswordNewValue { get; set; }

    public string Name { get; set; }

    public string Slug { get; set; }

    public List<string> PackageAcquisitionLocationOptions { get; set; }

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
}

public class UpdateExternalFeedResponse : SquidResponse<UpdateExternalFeedResponseData>, IHasWarnings
{
    /// <summary>What the request does not match in its type's catalog entry (an unknown type or field, a missing required one). Null when nothing; an AI agent's request is refused instead.</summary>
    [JsonPropertyName("warnings")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}

public class UpdateExternalFeedResponseData
{
    public ExternalFeedDto ExternalFeed { get; set; }
}
