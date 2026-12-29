using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>Asks about public values before a run is made: a run goes on without the person, so what only they can confirm has to be settled first.</summary>
public interface IAppSetupPublicValues : IScopedDependency
{
    /// <summary>
    /// What is newly confirmed, to be stored with the run. Throws when something is not. Whatever else publishing would refuse is left to the run, which says it; the run looks up the confirmations again when it publishes.
    /// </summary>
    Task<IReadOnlyList<PublicValueConfirmation>> ConfirmAsync(StartAppSetupCommand command, CancellationToken ct);
}

internal sealed class AppSetupPublicValues(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IPublishedProjectDataProvider projects, IDeployRecipeRegistry registry, IPublicValueGuard guard) : IAppSetupPublicValues
{
    public async Task<IReadOnlyList<PublicValueConfirmation>> ConfirmAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        var package = await FindAsync(command, ct).ConfigureAwait(false);

        if (package == null) return [];

        var project = await projects.FindByPackageAsync(package.SpaceId, package.PackageId, ct).ConfigureAwait(false);

        // The package of an app the person did not name, so they were not asked whether they may publish it. The run is refused for that.
        if (project?.Id != command.ProjectId) return [];

        if (!await IsBuiltAsync(package, project, ct).ConfigureAwait(false)) return [];

        var confirmed = guard.Confirm(await guard.ReviewAsync(package, ct).ConfigureAwait(false), command.ConfirmedPublicNames);

        EnsureLasting(confirmed);

        return confirmed;
    }

    // Null as well when it is not the file the person chose: the run ends with that.
    private async Task<BuiltInPackage> FindAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        try
        {
            var feed = await feeds.GetAsync(command.SpaceId.GetValueOrDefault(), ct).ConfigureAwait(false);
            var package = await packages.GetAsync(feed.Id, command.PackageId.Trim(), command.Version.Trim(), ct).ConfigureAwait(false);

            return command.PackageSha256 == null || string.Equals(command.PackageSha256, package?.Sha256, StringComparison.OrdinalIgnoreCase) ? package : null;
        }
        catch (BuiltInFeedNotFoundException)
        {
            return null;
        }
    }

    private async Task<bool> IsBuiltAsync(BuiltInPackage package, Project project, CancellationToken ct)
    {
        if (PackageFactsJson.Deserialize(package.Facts) is not { } facts) return false;

        if (RecipeOfApp.Choose(registry, facts, project) is not { } recipe) return false;

        if (DockerfileOfApp.IsBuiltBy(PublishedProjectMarker.TryParse(project?.Json)) && IsDockerfileOfApp(recipe, facts)) return true;

        try
        {
            return (await recipe.RenderAsync(new RecipeRenderContext { PackageId = package.PackageId, Facts = facts }, ct).ConfigureAwait(false)).Build != null;
        }
        catch (RecipeInputInvalidException)
        {
            return false;
        }
    }

    private static bool IsDockerfileOfApp(IDeployRecipe recipe, PackageFacts facts) => recipe.Kind == DockerfileRecipe.RecipeKind && !facts.Is(PackageFactKeys.MarkerDockerfile);

    // The run could not find it again.
    private static void EnsureLasting(IReadOnlyList<PublicValueConfirmation> confirmed)
    {
        if (confirmed.Any(c => c.ValueHash == null))
            throw new PublicValuesNotConfirmedException(confirmed.Select(c => c.Shown).ToList(), PublicValuesNotConfirmedException.NothingToKeepItWith);
    }
}
