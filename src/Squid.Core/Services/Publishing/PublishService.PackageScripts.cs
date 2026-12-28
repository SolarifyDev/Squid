using Squid.Core.Persistence.Entities.Deployments;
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

        // A step made before it could say whether the scripts run does not say it, and runs them.
        var stepsThatSay = project == null ? [] : await publishedProjects.OwnedActionsHavePropertyAsync(project.DeploymentProcessId, SpecialVariables.ActionTypes.TentaclePackage, SpecialVariables.Action.PackageRunScripts, ct).ConfigureAwait(false);

        if (stepsThatSay.Count > 0 && stepsThatSay.TrueForAll(says => says)) return;

        var files = await PackageScriptFilesAsync(ct).ConfigureAwait(false);

        if (files.Count == 0) return;

        if (!_ctx.Command.WithoutPackageScripts)
            throw new PackageScriptsNotRunException(files);

        _ctx.PackageScripts = new PublishPreviewPackageScriptsDto { Files = files, RanBefore = stepsThatSay.Count > 0 };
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
