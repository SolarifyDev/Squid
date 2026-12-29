using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.Recipes;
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
        _ctx.FolderBefore = here;
        _ctx.KeepsFiles = _ctx.KeepsFolderHere || stored?.Any(v => v.Key != _ctx.Command.EnvironmentId && !string.IsNullOrEmpty(v.Value)) == true;
    }

    // An empty folder is somebody's answer, and so is an empty database. When nobody gave one there is nothing to store, and Squid goes on asking about files the app writes and the database it needs.
    private Dictionary<string, string> OnlyWhatWasDecided(Dictionary<string, string> values)
    {
        if (_ctx.FolderBefore == null && !_ctx.Inputs.ContainsKey(PlanInputNames.KeepFolder)) values.Remove(PlanInputNames.KeepFolder);
        if (_ctx.DatabaseBefore == null && !_ctx.Inputs.ContainsKey(PlanInputNames.Database)) values.Remove(PlanInputNames.Database);
        if (_ctx.ConnectionBefore == null && !_ctx.HasDatabaseHere) values.Remove(PlanInputNames.DatabaseVariable);

        return values;
    }

    // Also when the app comes to this recipe from another one: its files would be gone without a word.
    private void EnsureRecipeKeepsFiles()
    {
        if (!_ctx.KeepsFolderHere || _ctx.Recipe.Declaration.Inputs.Any(i => i.Name == PlanInputNames.KeepFolder)) return;

        throw new RecipeInputInvalidException(PlanInputNames.KeepFolder, $"the recipe '{_ctx.Recipe.Kind}' cannot keep a folder of the app. Choose a recipe that runs it in a container on a Docker host, or give an empty value to stop keeping the folder");
    }

    // Each server would have files of its own, and what is written on one is not on the others.
    private void EnsureFilesAreOnOneServer(List<Machine> placed)
    {
        if (!_ctx.KeepsFolderHere || placed.Count < 2) return;

        throw new RecipeInputInvalidException(PlanInputNames.KeepFolder, $"the app would run on {placed.Count} servers ({string.Join(", ", placed.Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase))}), and each would have files of its own. Publish it to a role only one server has, or give an empty value to keep no folder");
    }

    private PublishPreviewKeptFilesDto DescribeKeptFiles()
    {
        var before = string.IsNullOrEmpty(_ctx.FolderBefore) ? null : _ctx.FolderBefore;
        var folder = _ctx.InputValues.GetValueOrDefault(PlanInputNames.KeepFolder);

        if (string.IsNullOrEmpty(folder)) folder = null;

        var written = WrittenFilesNobodyDecidedAbout();

        if (folder == null && before == null && written == null) return null;

        return new PublishPreviewKeptFilesDto { Folder = folder, FolderBefore = before, LimitMegabytes = KeptFiles.LimitMegabytes, OnlyOnServers = _ctx.FilesElsewhere, Written = written };
    }

    // Also for an app that is online already: it was published before Squid asked, or before the app wrote any.
    private PublishPreviewWrittenFilesDto WrittenFilesNobodyDecidedAbout()
    {
        if (_ctx.FolderBefore != null || _ctx.Inputs.ContainsKey(PlanInputNames.KeepFolder) || _ctx.Recipe.Declaration.Inputs.All(i => i.Name != PlanInputNames.KeepFolder)) return null;

        var found = (_ctx.Facts.Findings ?? []).Where(f => f.Key == PackageFindingKeys.WritesFiles).ToList();

        return found.Count == 0 ? null : new PublishPreviewWrittenFilesDto { File = found[0].Source?.File, Folders = found.Select(f => f.Value).Where(v => v != null).Distinct().ToList() };
    }

    // Only said: the script on the target decides, because it also sees files Squid was never told of.
    private async Task FindFilesElsewhereAsync(CancellationToken ct)
    {
        if (!_ctx.KeepsFolderHere || _ctx.Previewed.ProjectId is not { } projectId) return;

        var folder = _ctx.InputValues[PlanInputNames.KeepFolder];
        var known = (await readers.Volumes.FindFilesAsync(projectId, ct).ConfigureAwait(false)).Where(v => v.EnvironmentId == _ctx.Command.EnvironmentId && v.Folder == folder).ToList();

        if (known.Count == 0 || known.Any(v => _ctx.Targets.Any(t => t.Id == v.MachineId))) return;

        _ctx.FilesElsewhere = known.Select(v => v.MachineName).Distinct().ToList();
    }

    // Its script would start the app with empty files beside the kept ones.
    private async Task<bool> LeavesKeptFilesBehindAsync(ReleaseEntity release, CancellationToken ct) => _ctx.KeepsFolderHere && !OwnStepsReview.Mention(await StepsOfAsync(release, ct).ConfigureAwait(false), KeptFilesOfRelease.Variable);
}
