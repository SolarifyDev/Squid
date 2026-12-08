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

    /// <summary>
    /// Optional: the environment to publish to. Each recipe then says whether the environment has a target it runs on, and those that run there come first.
    /// The caller must be allowed on it, which the service checks when it reads it.
    /// </summary>
    [ResourceScopeExempt("the message is space-level; the environment's scope is checked when its targets are read")]
    public int? EnvironmentId { get; set; }
}

/// <summary>
/// What was detected in the version (its <c>facts</c>: a Dockerfile and its port, an index.html, a Node app, squid.yaml) and the recipes that fit it, best first, each
/// with why it fits, the inputs publishing with it asks for, the step types and target kinds it produces, and (given an environment) whether it runs there.
/// <c>inspected</c> is false for a version pushed before packages were inspected: push it again.
/// </summary>
public class GetRecipeRecommendationsResponse : SquidResponse<RecipeRecommendationsDto>
{
}
