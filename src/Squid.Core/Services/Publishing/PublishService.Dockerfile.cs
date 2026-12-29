using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>The Dockerfile an app was given because its project has none: which one this publish uses, and where it cannot be taken.</summary>
public sealed partial class PublishService
{
    private const string DockerfileWithParts = "an app of several parts names a Dockerfile of the project for each of them, and takes none here. Put it into the project and name it in the parts, or publish the project as another app";

    // As with the parts: going back to a version means going back to what it was built with. Only a text somebody gives now is checked, as one that was taken once must not keep an app from being published later.
    private async Task ChooseDockerfileAsync(CancellationToken ct)
    {
        _ctx.DockerfileShaBefore = PublishedProjectMarker.TryParse(_ctx.Project?.Json)?.DockerfileSha256;
        _ctx.DockerfileBefore = await DockerfileOfStepsAsync(ct).ConfigureAwait(false);
        _ctx.Dockerfile = _ctx.Command.Dockerfile switch
        {
            null => _ctx.DockerfileBefore,
            "" => null,
            var given => Checked(given)
        };

        if (_ctx.ExistingRelease != null) await GoBackToDockerfileOfReleaseAsync(_ctx.ExistingRelease, ct).ConfigureAwait(false);

        EnsurePartsHaveNoDockerfile();
        EnsureDockerfileIsNotLost();
    }

    private async Task GoBackToDockerfileOfReleaseAsync(ReleaseEntity release, CancellationToken ct)
    {
        await LookForDockerfileOfReleaseAsync(release, ct).ConfigureAwait(false);

        if (_ctx.Command.Dockerfile != null || _ctx.PartsLeftAloneOn.Count > 0) return;

        _ctx.Dockerfile = _ctx.ReleaseDockerfile;

        // Its steps know of no parts, as those of every version with such a Dockerfile, also when the app had some later.
        if (_ctx.Dockerfile != null && _ctx.Parts is { Count: 0 }) _ctx.Parts = null;
    }

    private AppDockerfile Checked(string given)
    {
        var dockerfile = readers.Dockerfiles.Check(given);

        return dockerfile.Problems.Count == 0 ? dockerfile : throw DockerfileOfApp.Refused(dockerfile.Problems);
    }

    // An app that never had one is asked nothing.
    private async Task<AppDockerfile> DockerfileOfStepsAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_ctx.DockerfileShaBefore)) return null;

        var kept = await publishedProjects.OwnedActionPropertyValuesAsync(_ctx.Project.DeploymentProcessId, null, SpecialVariables.Publishing.AppDockerfile, ct).ConfigureAwait(false);

        return AsKept(kept.Select(DockerfileOfApp.TryRead).FirstOrDefault(t => !string.IsNullOrEmpty(t)));
    }

    private AppDockerfile AsKept(string text) => text == null ? null : readers.Dockerfiles.Check(text);

    private async Task LookForDockerfileOfReleaseAsync(ReleaseEntity release, CancellationToken ct)
    {
        if (_ctx.DockerfileShaBefore == null && _ctx.Command.Dockerfile == null) return;

        _ctx.ReleaseDockerfile = AsKept(DockerfileOfApp.Of(await StepsOfAsync(release, ct).ConfigureAwait(false)));
    }

    private void EnsurePartsHaveNoDockerfile()
    {
        if (_ctx.Dockerfile == null || _ctx.Parts == null) return;

        throw DockerfileOfApp.Refused(_ctx.Command.Dockerfile == null ? "the app was given a Dockerfile, and an app of several parts takes none: each part names one of the project. Give an empty Dockerfile together with the parts to take it away" : DockerfileWithParts);
    }

    // An older server makes the steps again without what it does not know, and a person can take it out of them. The project still says that there was one: without this, the publish would say that the project has no Dockerfile,
    // or quietly become another kind of app.
    private void EnsureDockerfileIsNotLost()
    {
        var isLost = _ctx.Command.Dockerfile == null && _ctx.ExistingRelease == null && _ctx.DockerfileBefore == null && !string.IsNullOrEmpty(_ctx.DockerfileShaBefore);

        if (!isLost || _ctx.Facts.Is(PackageFactKeys.MarkerDockerfile)) return;

        var named = string.IsNullOrWhiteSpace(_ctx.Command.RecipeKind) ? registry.Select(_ctx.Facts).RequestedKind : _ctx.Command.RecipeKind.Trim();

        if (named != null && !IsDockerfileRecipe(named)) return;

        throw DockerfileOfApp.Refused($"the Dockerfile this app was given (SHA-256 {_ctx.DockerfileShaBefore}) is no longer in its steps: an older version of Squid published the app since then, or somebody took it out. Give it again, or give an empty one to go on without it. A preview of a version published before that still shows it");
    }

    private static bool IsDockerfileRecipe(string kind) => string.Equals(kind, DockerfileRecipe.RecipeKind, StringComparison.OrdinalIgnoreCase);

    // One the app has already is only kept when another recipe is named.
    private void EnsureRecipeTakesDockerfile()
    {
        if (string.IsNullOrEmpty(_ctx.Command.Dockerfile) || IsDockerfileRecipe(_ctx.Recipe.Kind)) return;

        throw DockerfileOfApp.Refused($"the recipe '{_ctx.Recipe.Kind}' was named for this version and builds no Dockerfile. Name the recipe {DockerfileRecipe.RecipeKind}, or leave the Dockerfile out");
    }

    private void EnsureKeptStepsHaveDockerfile()
    {
        if (_ctx.Command.Dockerfile == null || IsSame(_ctx.Dockerfile, _ctx.DockerfileBefore)) return;

        throw DockerfileOfApp.Refused("the app's steps were changed by hand, so Squid cannot change the Dockerfile in them. Leave it out to publish the app with the one it has, or let Squid make the steps again");
    }

    private static bool IsSame(AppDockerfile one, AppDockerfile other) => one?.Sha256 == other?.Sha256;

    /// <summary>What the project remembers: also that there was one, as long as nobody said that it is not needed.</summary>
    private string DockerfileShaAfter() => _ctx.Dockerfile?.Sha256 ?? (_ctx.Command.Dockerfile == null || _ctx.DockerfileShaBefore == null ? _ctx.DockerfileShaBefore : string.Empty);

    // Values that look private are asked about for what Squid builds without a Dockerfile of the project; one the project brings is built as it always was.
    private bool IsBuiltWithoutOwnDockerfile => _ctx.Plan.Build is { UsesOwnDockerfile: false };
}
