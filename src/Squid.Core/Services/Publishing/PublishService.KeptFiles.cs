using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>The folder an app keeps. It is remembered: a publish that says nothing about it must not lose the files, so only an empty value stops keeping them.</summary>
public sealed partial class PublishService
{
    private async Task ChooseKeptFolderAsync(bool isPreview, CancellationToken ct)
    {
        var stored = _ctx.Project == null ? null : await publishedProjects.FindEnvironmentVariableValuesAsync(_ctx.Project.VariableSetId, KeptFilesOfRelease.Variable, ct).ConfigureAwait(false);
        var here = stored?.GetValueOrDefault(_ctx.Command.EnvironmentId);

        foreach (var (name, value) in _ctx.Command.Inputs ?? new()) _ctx.Inputs.TryAdd(name, value);

        var isAsked = _ctx.Inputs.TryGetValue(PlanInputNames.KeepFolder, out var folder);

        // Whoever approves a plan is a person, so a preview only says what would happen.
        if (!isPreview && isAsked) keptFolder.EnsureMayChange(here, folder ?? string.Empty);
        if (!isAsked && !string.IsNullOrEmpty(here)) _ctx.Inputs[PlanInputNames.KeepFolder] = folder = here;

        _ctx.KeepsFolderHere = !string.IsNullOrWhiteSpace(folder);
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
    private async Task<bool> LeavesKeptFilesBehindAsync(ReleaseEntity release, CancellationToken ct) => _ctx.KeepsFolderHere && !OwnStepsReview.Mention(await StepsOfAsync(release, ct).ConfigureAwait(false), KeptFilesOfRelease.Variable);
}
