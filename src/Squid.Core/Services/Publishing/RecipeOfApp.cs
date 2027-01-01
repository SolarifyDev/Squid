using Squid.Core.Services.Publishing.AppDockerfiles;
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
    /// <param name="hasParts">Then only a recipe that runs parts will do, also one that does not fit the project as one program: every part says itself what it is built from.</param>
    /// <param name="hasDockerfile">Whether the app has a Dockerfile it was given, which only one recipe builds. Null: as it was last published.</param>
    public static IDeployRecipe Choose(IDeployRecipeRegistry registry, PackageFacts facts, Persistence.Entities.Deployments.Project project, bool hasParts = false, bool? hasDockerfile = null)
    {
        var selection = registry.Select(facts);
        var app = PublishedProjectMarker.TryParse(project?.Json);

        if ((hasDockerfile ?? !string.IsNullOrEmpty(app?.DockerfileSha256)) && selection.RequestedKind == null) return registry.Find(DockerfileRecipe.RecipeKind);

        // Its recipe could build nothing any more, so the app is looked at as a new one.
        if (DockerfileOfApp.IsBuiltBy(app) && !facts.Is(PackageFactKeys.MarkerDockerfile)) project = null;

        var chosen = Choose(registry, selection, facts, project);

        hasParts |= app?.Parts != null;

        if (!hasParts || selection.RequestedKind != null || chosen?.Declaration.RunsParts == true) return chosen;

        return selection.Candidates.Select(c => c.Kind).Concat(selection.ValidKinds).Select(registry.Find).FirstOrDefault(r => r.Declaration.RunsParts) ?? chosen;
    }

    private static IDeployRecipe Choose(IDeployRecipeRegistry registry, RecipeSelection selection, PackageFacts facts, Persistence.Entities.Deployments.Project project)
    {
        var best = registry.Find(selection.Candidates.FirstOrDefault()?.Kind);

        if (selection.RequestedKind != null) return best;

        var used = registry.Find(PublishedProjectMarker.TryParse(project?.Json)?.Recipe);

        if (used is IKeepsItsApps keeper && facts.Is(PackageFactKeys.MarkerDockerfile) && !keeper.CanMake(facts)) return registry.Find(DockerfileRecipe.RecipeKind);

        return used != null && (used.Declaration.ChangesOnlyWhenNamed || best?.Declaration.ChangesOnlyWhenNamed == true) ? used : best;
    }
}
