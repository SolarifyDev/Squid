using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>The recipe a version is published with when nobody names one.</summary>
internal static class RecipeOfApp
{
    /// <summary>
    /// The one that fits best, but the recipe an app runs with already when a change to the best one, or away from its own, has to be asked for. An app its recipe can no longer make takes the Dockerfile the project
    /// brings: that is what the refusal told the person to add. Null when none fits.
    /// </summary>
    public static IDeployRecipe Choose(IDeployRecipeRegistry registry, PackageFacts facts, Persistence.Entities.Deployments.Project project)
    {
        var selection = registry.Select(facts);
        var best = registry.Find(selection.Candidates.FirstOrDefault()?.Kind);

        if (selection.RequestedKind != null) return best;

        var used = registry.Find(PublishedProjectMarker.TryParse(project?.Json)?.Recipe);

        if (used is IKeepsItsApps keeper && facts.Is(PackageFactKeys.MarkerDockerfile) && !keeper.CanMake(facts)) return registry.Find(DockerfileRecipe.RecipeKind);

        return used != null && (used.Declaration.ChangesOnlyWhenNamed || best?.Declaration.ChangesOnlyWhenNamed == true) ? used : best;
    }
}
