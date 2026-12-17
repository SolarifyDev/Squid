using Squid.Core.Services.Deployments.Deployments.Exceptions;
using Squid.Message.Commands.Deployments.Deployment;

namespace Squid.Core.Services.Deployments.Deployments;

public partial class DeploymentService
{
    // The one check a deployment makes of the version its caller named: the preview and the create both run it, so a release whose version changed after the preview is refused at the create.
    // It runs after the caller's permission on the release was checked, and reads only the release's own project.
    private async Task EnsureReleaseVersionAsync(CreateDeploymentCommand command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.ReleaseVersion)) return;

        var release = await _releaseDataProvider.GetReleaseByIdAsync(command.ReleaseId, cancellationToken).ConfigureAwait(false);

        if (release == null || IsVersion(release.Version, command.ReleaseVersion)) return;

        var message = await ReleaseVersionMismatchMessageAsync(release, command.ReleaseVersion, cancellationToken).ConfigureAwait(false);

        throw new ReleaseVersionMismatchException(release.Id, command.ReleaseVersion.Trim(), message);
    }

    private static bool IsVersion(string actual, string requested) => string.Equals(actual?.Trim(), requested.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<string> ReleaseVersionMismatchMessageAsync(Persistence.Entities.Deployments.Release release, string requestedVersion, CancellationToken cancellationToken)
    {
        var project = await _projectDataProvider.GetProjectByIdAsync(release.ProjectId, cancellationToken).ConfigureAwait(false);
        var holders = await ReleasesOfVersionAsync(release.ProjectId, requestedVersion, cancellationToken).ConfigureAwait(false);

        return DeploymentPreviewReasons.ReleaseVersionMismatch(release.Id, project?.Name, release.Version, requestedVersion, holders);
    }

    private async Task<List<ReleaseOfVersion>> ReleasesOfVersionAsync(int projectId, string version, CancellationToken cancellationToken)
    {
        var releases = await _releaseDataProvider.GetReleasesOfVersionAsync(projectId, version, cancellationToken).ConfigureAwait(false);
        var channels = await _prompts.Channels.GetChannelsAsync(releases.Select(r => r.ChannelId).Distinct().ToList(), cancellationToken).ConfigureAwait(false);

        return releases.Select(r => new ReleaseOfVersion(r.Id, channels.FirstOrDefault(c => c.Id == r.ChannelId)?.Name)).ToList();
    }
}
