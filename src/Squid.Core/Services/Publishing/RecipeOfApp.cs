using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>The recipe a version is published with when nobody names one.</summary>
internal static class RecipeOfApp
{
    /// <summary>The one that fits best, but the recipe an app runs with already when a change to the best one, or away from its own, has to be asked for. Null when none fits.</summary>
    public static IDeployRecipe Choose(IDeployRecipeRegistry registry, RecipeSelection selection, Persistence.Entities.Deployments.Project project)
    {
        var best = registry.Find(selection.Candidates.FirstOrDefault()?.Kind);

        if (selection.RequestedKind != null) return best;

        var used = registry.Find(PublishedProjectMarker.TryParse(project?.Json)?.Recipe);

        return used != null && (used.Declaration.ChangesOnlyWhenNamed || best?.Declaration.ChangesOnlyWhenNamed == true) ? used : best;
    }
}
