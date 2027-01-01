using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>
/// A version that has a release deploys the steps it was made with, whatever is said now. When those leave out something that was asked for, the publish is refused, but only at the end: everything a new version would be refused or
/// asked for comes first, so whoever publishes the same files as another version meets no further question.
/// </summary>
public sealed partial class PublishService
{
    private async Task LookForReleaseAsync(CancellationToken ct)
    {
        if (_ctx.ExistingRelease != null) _ctx.ReleaseIsWithout = await FindWhatIsMissingAsync(_ctx.ExistingRelease, ct).ConfigureAwait(false);
    }

    // Publishing the package waits for this publish, making a release by hand does not.
    private async Task LookForReleaseMadeMeanwhileAsync(ReleaseEntity release, CancellationToken ct)
    {
        await LookForPartsOfReleaseAsync(release, ct).ConfigureAwait(false);
        await LookForDockerfileOfReleaseAsync(release, ct).ConfigureAwait(false);

        _ctx.ReleaseIsWithout = await FindWhatIsMissingAsync(release, ct).ConfigureAwait(false);
    }

    /// <summary>The version's release has all that is asked for, so nothing about the app's steps is decided now.</summary>
    private bool DeploysItsRelease => _ctx.ExistingRelease != null && _ctx.ReleaseIsWithout == null;

    private async Task FindReleaseOfThisVersionAsync(CancellationToken ct)
    {
        if (_ctx.Project is not { } project) return;

        var channel = await readers.Channels.GetDefaultChannelByProjectIdAsync(project.Id, ct).ConfigureAwait(false);

        _ctx.ExistingRelease = channel == null ? null : await releaseData.GetReleaseByVersionAsync(project.Id, channel.Id, _ctx.Package.Version, ct).ConfigureAwait(false);
    }

    // Only what was asked for, or what the app cannot do without. That its steps would be made differently today is no reason: going back to a version means going back to what it was.
    private async Task<ReleaseWithoutSettingsException> FindWhatIsMissingAsync(ReleaseEntity release, CancellationToken ct)
    {
        if (_ctx.PartsLeftAloneOn.Count > 0)
            return new ReleaseWithoutSettingsException(AppPartRules.Field, ReleaseSettings.Parts, RunningParts.Describe(release.Version, _ctx.PartsLeftAloneOn));

        if (!PartsOfApp.AreSame(_ctx.ReleaseParts, _ctx.Parts))
            return new ReleaseWithoutSettingsException(AppPartRules.Field, ReleaseSettings.Parts, $"version {release.Version} was published with the parts the app had then, and stays as it is. Upload the app again as a new version to change them");

        if (_ctx.Command.Dockerfile != null && !IsSame(_ctx.ReleaseDockerfile, _ctx.Dockerfile))
            return new ReleaseWithoutSettingsException(DockerfileOfApp.Field, ReleaseSettings.Dockerfile, $"version {release.Version} was published with {(_ctx.ReleaseDockerfile == null ? "no Dockerfile of the app's" : "another Dockerfile")}, and stays as it is. Upload the app again as a new version to change it");

        if (await LeavesOutVariablesAsync(release, ct).ConfigureAwait(false))
            return new ReleaseWithoutSettingsException(AppVariableService.Field, ReleaseSettings.Variables, $"version {release.Version} was first published when the app {await VariablesItHadAsync(release, ct).ConfigureAwait(false)}, so it would start without them. Upload the app again as a new version");

        if (await CannotBuildAgainAsync(release, ct).ConfigureAwait(false))
            return new ReleaseWithoutSettingsException(PlanInputNames.BuildAgain, ReleaseSettings.BuildAgain, $"version {release.Version} was published with steps that cannot build it again, and stays as it is. Upload the app again as a new version, which is always built");

        if (await HasOtherStepsAsync(release, ct).ConfigureAwait(false))
            return new ReleaseWithoutSettingsException(StepsChangedByHandException.Field, ReleaseSettings.Steps, $"version {release.Version} was published with other steps and stays as it is. Publish a new version to have it with the ones you chose");

        return null;
    }

    // What is stored for a part this version does not have concerns nobody who goes back to it; a value given with this very publish does.
    private async Task<bool> LeavesOutVariablesAsync(ReleaseEntity release, CancellationToken ct)
    {
        if (_ctx.Variables.Variables.Any(v => v.Part != null && v.Change is AppVariableChange.Set or AppVariableChange.Generate && !PartNames(_ctx.ReleaseParts).Contains(v.Part))) return true;
        if (_ctx.Variables.PrefixesInEnvironment.Count == 0) return false;

        var steps = await StepsOfAsync(release, ct).ConfigureAwait(false);

        return _ctx.Variables.PrefixesInEnvironment.Any(prefix => !OwnStepsReview.Mention(steps, prefix));
    }

    private async Task<string> VariablesItHadAsync(ReleaseEntity release, CancellationToken ct) => OwnStepsReview.Mention(await StepsOfAsync(release, ct).ConfigureAwait(false), AppVariableNames.Prefix) ? "did not have all of the variables it has now" : "had no variables";

    // Seen from the release, not from the answer: a version published a second time, after it was published with that very answer, has what was asked for.
    private async Task<bool> HasOtherStepsAsync(ReleaseEntity release, CancellationToken ct)
    {
        if (_ctx.Command.Steps == null) return false;

        var now = await ownSteps.ReviewAsync(_ctx.Project, _ctx.FeedId, _ctx.TargetRoles, ct).ConfigureAwait(false);
        var released = await StepsSha256Async(release, ct).ConfigureAwait(false);

        if (now == null || released == now.Sha256 && !now.AreChanged) return false;

        return _ctx.Command.Steps == PublishStepsAnswers.Replace ? released == _ctx.Command.StepsSha256?.ToLowerInvariant() : now.AreChanged && released != now.Sha256;
    }

    private async Task<string> StepsSha256Async(ReleaseEntity release, CancellationToken ct) => OwnStepsComparison.Sha256(OwnStepsReader.Of(await StepsOfAsync(release, ct).ConfigureAwait(false)));

    private async Task<DeploymentProcessSnapshotDataDto> StepsOfAsync(ReleaseEntity release, CancellationToken ct) => (await readers.Snapshots.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, ct).ConfigureAwait(false)).Data;

    // Somebody who published the app meanwhile is said first: then the same files are no answer either.
    private async Task EnsureReleaseHasWhatIsAskedAsync(CancellationToken ct)
    {
        if (_ctx.ReleaseIsWithout is not { } missing) return;

        await EnsureNothingNewerAsync(ct).ConfigureAwait(false);

        throw missing;
    }
}
