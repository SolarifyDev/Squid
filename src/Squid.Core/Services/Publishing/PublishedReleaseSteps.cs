using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.Publishing;

public interface IPublishedReleaseSteps : IScopedDependency
{
    /// <summary>Whether deploying the release runs nothing but what publishing put there: no step, and no further action in a step, that a person added. False when it cannot be told. What is switched off does not count.</summary>
    Task<bool> AreAllOwnAsync(int releaseId, CancellationToken ct);
}

public sealed class PublishedReleaseSteps(IReleaseDataProvider releases, IDeploymentSnapshotService snapshots) : IPublishedReleaseSteps
{
    public async Task<bool> AreAllOwnAsync(int releaseId, CancellationToken ct)
    {
        var release = await releases.GetReleaseByIdAsync(releaseId, ct).ConfigureAwait(false);

        if (release == null) return false;

        var process = await snapshots.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, ct).ConfigureAwait(false);
        var steps = process?.Data?.StepSnapshots.Where(s => !s.IsDisabled).ToList() ?? [];

        return steps.Count > 0 && steps.All(IsOwn);
    }

    // Publishing makes its steps with one action each.
    private static bool IsOwn(DeploymentStepSnapshotDataDto step) => step.Properties.ContainsKey(PublishedProjectMarker.OwnedStepProperty) && step.ActionSnapshots.Count(a => !a.IsDisabled) <= 1;
}
