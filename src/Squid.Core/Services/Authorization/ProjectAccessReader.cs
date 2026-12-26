using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>Reads the access settings of projects that authorization decides by. An installation where no project was made private or open pays one read of an empty table.</summary>
public interface IProjectAccessReader : IScopedDependency
{
    /// <summary>Which spaces hold private or open projects, and which of those the teams belong to: one read, however many projects have a setting.</summary>
    Task<ProjectAccessInUse> GetInUseAsync(IReadOnlyCollection<int> teamIds, CancellationToken ct);

    /// <summary>The settings of the projects the targets sit in; reads nothing when no grant depends on them.</summary>
    Task<ProjectAccessLevels> GetLevelsAsync(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct);
}

public sealed class ProjectAccessReader(IRepository repository) : IProjectAccessReader
{
    private sealed record InUse(int SpaceId, int Access, bool HasTeam);

    // Steps through the index from one space and setting to the next, instead of reading the setting of every project on every request.
    public async Task<ProjectAccessInUse> GetInUseAsync(IReadOnlyCollection<int> teamIds, CancellationToken ct)
    {
        var teams = teamIds.ToArray();

        var inUse = await repository.Database.SqlQuery<InUse>($"""
            -- resource-scope-project-access
            WITH RECURSIVE in_use AS (
                (SELECT space_id, access FROM project_access ORDER BY space_id, access LIMIT 1)
                UNION ALL
                SELECT following.space_id, following.access FROM in_use CROSS JOIN LATERAL (SELECT a.space_id, a.access FROM project_access a WHERE (a.space_id, a.access) > (in_use.space_id, in_use.access) ORDER BY a.space_id, a.access LIMIT 1) following
            )
            SELECT space_id, access, EXISTS (SELECT 1 FROM team t WHERE t.id = ANY ({teams}) AND t.space_id = in_use.space_id) AS has_team FROM in_use
            """).ToListAsync(ct).ConfigureAwait(false);

        return new ProjectAccessInUse(SpacesWith(ProjectAccess.Private), SpacesWith(ProjectAccess.Open), inUse.Where(x => x.HasTeam).Select(x => x.SpaceId).ToHashSet());

        HashSet<int> SpacesWith(ProjectAccess access) => inUse.Where(x => x.Access == (int)access).Select(x => x.SpaceId).ToHashSet();
    }

    public async Task<ProjectAccessLevels> GetLevelsAsync(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct)
    {
        if (!grants.Any(ResourceScopeRules.DependsOnProjectAccess)) return ProjectAccessLevels.AllFollowSpace;

        return new ProjectAccessLevels(await LevelsOfAsync(targets, ct).ConfigureAwait(false)) { GroupsWithAnOpenProject = await GroupsWithAnOpenProjectAsync(grants, targets, ct).ConfigureAwait(false) };
    }

    private async Task<IReadOnlyDictionary<int, ProjectAccess>> LevelsOfAsync(IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct)
    {
        var projectIds = targets.Where(t => ResourceScopeRules.IsBound(t.ProjectId)).Select(t => t.ProjectId.Value).Distinct().ToList();

        if (projectIds.Count == 0) return new Dictionary<int, ProjectAccess>();

        var levels = await repository.QueryNoTracking<ProjectAccessSetting>(a => projectIds.Contains(a.ProjectId)).TagWith(ResourceScopeQueryTags.ProjectAccess).ToListAsync(ct).ConfigureAwait(false);

        return levels.ToDictionary(a => a.ProjectId, a => a.Access);
    }

    // Asked only for somebody who sees open projects as a member and names a group; the same lookup as the group list uses.
    private async Task<IReadOnlySet<int>> GroupsWithAnOpenProjectAsync(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct)
    {
        var groupIds = targets.Where(ResourceScopeRules.IsGroupOnly).Select(t => t.ProjectGroupId.Value).Distinct().ToList();

        if (groupIds.Count == 0 || !grants.Any(permission => permission.Grants.Any(grant => grant.OpenProjectsOnly))) return new HashSet<int>();

        var open = repository.QueryNoTracking<ProjectAccessSetting>(a => a.Access == ProjectAccess.Open);
        var groups = await repository.QueryNoTracking<Project>(p => groupIds.Contains(p.ProjectGroupId) && open.Any(a => a.ProjectId == p.Id)).Select(p => p.ProjectGroupId).Distinct().TagWith(ResourceScopeQueryTags.ProjectAccess).ToListAsync(ct).ConfigureAwait(false);

        return groups.ToHashSet();
    }
}
