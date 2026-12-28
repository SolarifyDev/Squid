using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>
/// An app never runs the PreDeploy and PostDeploy scripts of its package. The first publish that would leave some out is refused until the caller says so; once the app's package step
/// says it too, no later version is asked about.
/// </summary>
public sealed partial class PublishService
{
    private async Task EnsurePackageScriptsAreAgreedAsync(CancellationToken ct)
    {
        if (!LeavesPackageScriptsOut() || _ctx.Facts.Get(PackageFactKeys.PackageScripts) == PackageFactKeys.NoPackageScripts) return;

        var project = await publishedProjects.FindByPackageAsync(_ctx.Package.SpaceId, _ctx.Package.PackageId, ct).ConfigureAwait(false);

        if (project != null && await HasReleaseOfThisVersionAsync(project, ct).ConfigureAwait(false)) return;

        // A step made before it could say so runs the scripts, and so does one a person set to run them.
        var stepValues = project == null ? [] : await publishedProjects.OwnedActionPropertyValuesAsync(project.DeploymentProcessId, SpecialVariables.ActionTypes.TentaclePackage, SpecialVariables.Action.PackageRunScripts, ct).ConfigureAwait(false);

        if (stepValues.Count > 0 && stepValues.TrueForAll(KeepsSteps ? SaysWhether : PackageScripts.AreLeftOut)) return;

        var files = await PackageScriptFilesAsync(ct).ConfigureAwait(false);

        if (files.Count == 0) return;

        // Leaving them out means making the steps again, which is asked first.
        if (_ctx.StepsDecision?.Open is { } changed)
            throw new StepsChangedByHandException(changed);

        if (!_ctx.Command.WithoutPackageScripts)
            throw new PackageScriptsNotRunException(files);

        _ctx.PackageScripts = new PublishPreviewPackageScriptsDto { Files = files, RanBefore = stepValues.Count > 0 };
    }

    // In steps a person keeps, True was chosen in Deploy on purpose.
    private static bool SaysWhether(string runPackageScripts) => bool.TryParse(runPackageScripts, out _);

    // Squid makes no other change to steps a person keeps.
    private async Task LeaveScriptsOutOfKeptStepsAsync(CancellationToken ct)
    {
        if (KeepsSteps && _ctx.PackageScripts != null) await publishedProjects.LeavePackageScriptsOutAsync(_ctx.Project.DeploymentProcessId, ct).ConfigureAwait(false);
    }

    private bool LeavesPackageScriptsOut() => _ctx.Plan.Steps.SelectMany(s => s.Actions).Any(a => a.Properties.ContainsKey(SpecialVariables.Action.PackageRunScripts));

    // Its release deploys the process it was made with, whatever is said now.
    private async Task<bool> HasReleaseOfThisVersionAsync(Project project, CancellationToken ct)
    {
        var channel = await readers.Channels.GetDefaultChannelByProjectIdAsync(project.Id, ct).ConfigureAwait(false);

        return channel != null && await releaseData.GetReleaseByVersionAsync(project.Id, channel.Id, _ctx.Package.Version, ct).ConfigureAwait(false) != null;
    }

    private async Task<List<string>> PackageScriptFilesAsync(CancellationToken ct)
    {
        if (_ctx.Facts.Get(PackageFactKeys.PackageScripts) is { } known) return known.Split(", ").ToList();

        return (await readers.StoredScripts.FindAsync(_ctx.Package, ct).ConfigureAwait(false)).ToList();
    }
}
