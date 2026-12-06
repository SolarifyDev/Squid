using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Requests.Publishing;

[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Suggest deployment recipes for a package version.")]
public class GetRecipeRecommendationsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>The id of a package in the space's built-in feed.</summary>
    public string PackageId { get; set; }

    /// <summary>A version of it that is stored.</summary>
    public string Version { get; set; }
}

/// <summary>
/// What was detected in the version (its <c>facts</c>: a Dockerfile and its port, an index.html, a Node app, squid.yaml) and the recipes that fit it, best first, each
/// with why it fits and the inputs publishing with it asks for. <c>inspected</c> is false for a version pushed before packages were inspected: push it again.
/// </summary>
public class GetRecipeRecommendationsResponse : SquidResponse<RecipeRecommendationsDto>
{
}
