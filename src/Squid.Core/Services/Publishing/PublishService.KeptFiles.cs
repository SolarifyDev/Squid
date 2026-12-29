using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>The folder an app keeps. It is remembered: a publish that says nothing about it must not lose the files, so only an empty value stops keeping them.</summary>
public sealed partial class PublishService
{
    private static readonly string KeepFolderVariable = PlanInputVariables.Name(PlanInputNames.KeepFolder);

    private async Task ChooseKeptFolderAsync(CancellationToken ct)
    {
        var stored = _ctx.Project == null ? null : await publishedProjects.FindEnvironmentVariableValuesAsync(_ctx.Project.VariableSetId, KeepFolderVariable, ct).ConfigureAwait(false);
        var here = stored?.GetValueOrDefault(_ctx.Command.EnvironmentId);

        var given = _ctx.GivenInputs.FirstOrDefault(i => string.Equals(i.Key, PlanInputNames.KeepFolder, StringComparison.OrdinalIgnoreCase));

        if (given.Key == null && !string.IsNullOrEmpty(here)) _ctx.GivenInputs[PlanInputNames.KeepFolder] = here;

        _ctx.KeepsFolderHere = !string.IsNullOrWhiteSpace(given.Key == null ? here : given.Value);
        _ctx.KeptFolderHere = here != null;
        _ctx.KeepsFiles = _ctx.KeepsFolderHere || stored?.Any(v => v.Key != _ctx.Command.EnvironmentId && !string.IsNullOrEmpty(v.Value)) == true;
    }

    // Also when the app comes to this recipe from another one: its files would be gone without a word.
    private void EnsureRecipeKeepsFiles()
    {
        if (!_ctx.KeepsFolderHere || _ctx.Recipe.Declaration.Inputs.Any(i => i.Name == PlanInputNames.KeepFolder)) return;

        throw new RecipeInputInvalidException(PlanInputNames.KeepFolder, $"the recipe '{_ctx.Recipe.Kind}' cannot keep a folder of the app. Choose a recipe that runs it in a container on a Docker host, or give an empty value to stop keeping the folder");
    }

    // Its script would start the app with empty files beside the kept ones.
    private async Task<bool> LeavesKeptFilesBehindAsync(ReleaseEntity release, CancellationToken ct) => _ctx.KeepsFolderHere && !OwnStepsReview.Mention(await StepsOfAsync(release, ct).ConfigureAwait(false), KeepFolderVariable);
}
