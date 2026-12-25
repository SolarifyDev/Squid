using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>
/// None of the enabled targets the publish would deploy to is of a kind the chosen recipe runs on (a Docker host recipe on Kubernetes targets): the deployment
/// could only fail there. Names a recipe that fits the package and runs on those targets, when one does.
/// </summary>
public sealed class PublishRecipeTargetMismatchException(string recipeKind, IReadOnlyList<ActionTargetKind> recipeTargetKinds, IReadOnlyList<ActionTargetKind> foundTargetKinds, int environmentId, string alternativeKind) : InvalidOperationException(
    $"The recipe '{recipeKind}' runs on {string.Join(", ", recipeTargetKinds)} targets, but the enabled targets this publish deploys to in environment {environmentId} are {string.Join(", ", foundTargetKinds)}. " +
    (alternativeKind == null ? "No recipe that fits this package runs on them: publish to targets of a kind the recipe runs on." : $"The recipe '{alternativeKind}' runs there: publish with recipeKind '{alternativeKind}'."))
{
    public string RecipeKind { get; } = recipeKind;

    public IReadOnlyList<ActionTargetKind> FoundTargetKinds { get; } = foundTargetKinds;

    public string AlternativeKind { get; } = alternativeKind;
}
