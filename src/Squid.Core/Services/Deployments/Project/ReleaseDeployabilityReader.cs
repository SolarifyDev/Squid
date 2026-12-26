using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Deployments.Project;

public interface IReleaseDeployabilityReader : IScopedDependency
{
    /// <summary>
    /// The environments each release of one project can be deployed to now, by release id. It is what each release's own progression says, so it needs what
    /// reading that needs: a caller who may not view the project's releases gets nothing.
    /// </summary>
    Task<Dictionary<int, List<int>>> GetDeployableEnvironmentsAsync(int projectId, List<ReleaseEntity> releases, CancellationToken ct);
}

public sealed class ReleaseDeployabilityReader(ILifecycleResolver lifecycleResolver, ILifecycleProgressionEvaluator progressionEvaluator, IResourceScopeResolverRegistry scopeResolvers, IAuthorizationService authorization, ICurrentUser currentUser) : IReleaseDeployabilityReader
{
    public async Task<Dictionary<int, List<int>>> GetDeployableEnvironmentsAsync(int projectId, List<ReleaseEntity> releases, CancellationToken ct)
    {
        var result = new Dictionary<int, List<int>>();

        if (releases.Count == 0 || !await MayViewReleasesAsync(releases[0], ct).ConfigureAwait(false)) return result;

        foreach (var channelReleases in releases.GroupBy(r => r.ChannelId, r => r.Id))
        {
            var lifecycle = await lifecycleResolver.ResolveLifecycleAsync(projectId, channelReleases.Key, ct).ConfigureAwait(false);
            var progressions = await progressionEvaluator.EvaluateProgressionForReleasesAsync(lifecycle.Id, channelReleases.ToList(), ct).ConfigureAwait(false);

            foreach (var (releaseId, progression) in progressions) result[releaseId] = progression.AllowedEnvironmentIds;
        }

        return result;
    }

    // Every release sits where its project does, so one stands for all of them. An internal caller sees everything.
    private async Task<bool> MayViewReleasesAsync(ReleaseEntity release, CancellationToken ct)
    {
        if (currentUser.IsInternal) return true;

        if (currentUser.Id is not { } userId) return false;

        var targets = await scopeResolvers.Get(ResourceKind.Release).ResolveAsync([release.Id], ct).ConfigureAwait(false);
        var request = new PermissionCheckRequest { UserId = userId, Permission = Permission.ReleaseView, SpaceId = release.SpaceId, Targets = targets };

        return (await authorization.CheckPermissionAsync(request, ct).ConfigureAwait(false)).IsAuthorized;
    }
}
