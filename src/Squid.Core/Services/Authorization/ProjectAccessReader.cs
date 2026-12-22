using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>Reads the access settings of projects that authorization decides by. An installation where no project was made private or open pays one read of an empty index.</summary>
public interface IProjectAccessReader : IScopedDependency
{
    Task<ProjectAccessInUse> GetInUseAsync(CancellationToken ct);

    /// <summary>The settings of the projects the targets sit in; reads nothing when no grant depends on them.</summary>
    Task<ProjectAccessLevels> GetLevelsAsync(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct);

    /// <summary>The spaces the teams belong to.</summary>
    Task<HashSet<int>> GetTeamSpaceIdsAsync(IReadOnlyCollection<int> teamIds, CancellationToken ct);
}

public sealed class ProjectAccessReader(IRepository repository) : IProjectAccessReader
{
    public async Task<ProjectAccessInUse> GetInUseAsync(CancellationToken ct)
    {
        var inUse = await repository.QueryNoTracking<Project>(p => p.Access != ProjectAccess.FollowsSpace).Select(p => new { p.SpaceId, p.Access }).Distinct().TagWith(ResourceScopeQueryTags.ProjectAccess).ToListAsync(ct).ConfigureAwait(false);

        if (inUse.Count == 0) return ProjectAccessInUse.None;

        return new ProjectAccessInUse(inUse.Any(x => x.Access == ProjectAccess.Private), inUse.Where(x => x.Access == ProjectAccess.Open).Select(x => x.SpaceId).ToHashSet());
    }

    public async Task<ProjectAccessLevels> GetLevelsAsync(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct)
    {
        var projectIds = targets.Where(t => ResourceScopeRules.IsBound(t.ProjectId)).Select(t => t.ProjectId.Value).Distinct().ToList();

        if (projectIds.Count == 0 || !grants.Any(ResourceScopeRules.DependsOnProjectAccess)) return ProjectAccessLevels.AllFollowSpace;

        var levels = await repository.QueryNoTracking<Project>(p => projectIds.Contains(p.Id) && p.Access != ProjectAccess.FollowsSpace).Select(p => new { p.Id, p.Access }).TagWith(ResourceScopeQueryTags.ProjectAccess).ToListAsync(ct).ConfigureAwait(false);

        return new ProjectAccessLevels(levels.ToDictionary(p => p.Id, p => p.Access));
    }

    public async Task<HashSet<int>> GetTeamSpaceIdsAsync(IReadOnlyCollection<int> teamIds, CancellationToken ct)
    {
        var spaceIds = await repository.QueryNoTracking<Team>(t => teamIds.Contains(t.Id)).Select(t => t.SpaceId).Distinct().TagWith(ResourceScopeQueryTags.ProjectAccess).ToListAsync(ct).ConfigureAwait(false);

        return spaceIds.ToHashSet();
    }
}
