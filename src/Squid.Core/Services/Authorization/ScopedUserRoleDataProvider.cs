using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.DataSeeding;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Core.Services.Authorization;

public interface IScopedUserRoleDataProvider : IScopedDependency
{
    Task<List<ScopedUserRole>> GetByTeamIdsAsync(List<int> teamIds, CancellationToken ct = default);
    Task<PagedResult<ScopedUserRole>> GetPageByTeamIdAsync(int teamId, int skip, int take, CancellationToken ct = default);

    /// <summary>The roles held by the person or by one of the teams, each with its project, project group and environment scope, in ONE query.</summary>
    Task<List<ScopedUserRoleWithScope>> GetWithScopesByHolderAsync(int userId, List<int> teamIds, CancellationToken ct = default);

    /// <summary>The roles the team holds, each with its scope, in one query.</summary>
    Task<List<ScopedUserRoleWithScope>> GetWithScopesByTeamAsync(int teamId, CancellationToken ct = default);

    /// <summary>Every assignment of the user role, to a team or a person, each with its scope, in one query.</summary>
    Task<List<ScopedUserRoleWithScope>> GetWithScopesByUserRoleAsync(int userRoleId, CancellationToken ct = default);

    /// <summary>Every assignment limited to the project group, to a team or a person, each with its whole scope, in one query.</summary>
    Task<List<ScopedUserRoleWithScope>> GetWithScopesByProjectGroupAsync(int projectGroupId, CancellationToken ct = default);

    /// <summary>The ids of the user roles held by the person or by one of the teams.</summary>
    Task<List<int>> GetUserRoleIdsByHolderAsync(int userId, List<int> teamIds, CancellationToken ct = default);

    Task<List<int>> GetProjectScopeAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task<List<int>> GetEnvironmentScopeAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task<List<int>> GetProjectGroupScopeAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task AddAsync(ScopedUserRole scopedRole, bool forceSave = true, CancellationToken ct = default);

    /// <summary>True for a role given to one person rather than to a team.</summary>
    Task<bool> IsHeldByPersonAsync(int scopedUserRoleId, CancellationToken ct = default);

    /// <summary>Removes a role held by a team. A role held by one person is not a team's to remove and is left as it is.</summary>
    Task DeleteAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task SetProjectScopeAsync(int scopedUserRoleId, List<int> projectIds, CancellationToken ct = default);
    Task SetEnvironmentScopeAsync(int scopedUserRoleId, List<int> environmentIds, CancellationToken ct = default);
    Task SetProjectGroupScopeAsync(int scopedUserRoleId, List<int> projectGroupIds, CancellationToken ct = default);
}

public class ScopedUserRoleDataProvider(IUnitOfWork unitOfWork, IRepository repository) : IScopedUserRoleDataProvider
{
    public async Task<List<ScopedUserRole>> GetByTeamIdsAsync(List<int> teamIds, CancellationToken ct = default)
    {
        return await OfTeams(teamIds).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<PagedResult<ScopedUserRole>> GetPageByTeamIdAsync(int teamId, int skip, int take, CancellationToken ct = default)
    {
        var query = OfTeams([teamId]);

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var items = await query.OrderBy(r => r.Id).Skip(skip).Take(take).ToListAsync(ct).ConfigureAwait(false);

        return new PagedResult<ScopedUserRole> { Items = items, TotalCount = totalCount };
    }

    private IQueryable<ScopedUserRole> OfTeams(List<int> teamIds) => repository.Query<ScopedUserRole>(x => x.TeamId != null && teamIds.Contains(x.TeamId.Value));

    public Task<List<ScopedUserRoleWithScope>> GetWithScopesByHolderAsync(int userId, List<int> teamIds, CancellationToken ct = default) => WithScopesAsync(HeldBy(userId, teamIds), ct);

    public Task<List<ScopedUserRoleWithScope>> GetWithScopesByTeamAsync(int teamId, CancellationToken ct = default) => WithScopesAsync(repository.QueryNoTracking<ScopedUserRole>(r => r.TeamId == teamId), ct);

    public Task<List<ScopedUserRoleWithScope>> GetWithScopesByUserRoleAsync(int userRoleId, CancellationToken ct = default) => WithScopesAsync(repository.QueryNoTracking<ScopedUserRole>(r => r.UserRoleId == userRoleId), ct);

    public Task<List<ScopedUserRoleWithScope>> GetWithScopesByProjectGroupAsync(int projectGroupId, CancellationToken ct = default)
    {
        var limited = repository.QueryNoTracking<ScopedUserRoleProjectGroup>(s => s.ProjectGroupId == projectGroupId).Select(s => s.ScopedUserRoleId);

        return WithScopesAsync(repository.QueryNoTracking<ScopedUserRole>(r => limited.Contains(r.Id)), ct);
    }

    private async Task<List<ScopedUserRoleWithScope>> WithScopesAsync(IQueryable<ScopedUserRole> held, CancellationToken ct)
    {
        var rows = await QueryRoleAndScopeRows(held).ToListAsync(ct).ConfigureAwait(false);

        return rows.GroupBy(r => r.RoleId).Select(ToRoleWithScope).ToList();
    }

    public async Task<List<int>> GetUserRoleIdsByHolderAsync(int userId, List<int> teamIds, CancellationToken ct = default) => await HeldBy(userId, teamIds).Select(r => r.UserRoleId).Distinct().ToListAsync(ct).ConfigureAwait(false);

    private IQueryable<ScopedUserRole> HeldBy(int userId, List<int> teamIds) => repository.QueryNoTracking<ScopedUserRole>(r => r.UserId == userId || (r.TeamId != null && teamIds.Contains(r.TeamId.Value)));

    // One UNION ALL: a row per role (Kind 0) plus a row per scope entry (1 project, 2 project group, 3 environment), which only names its role.
    private IQueryable<RoleScopeRow> QueryRoleAndScopeRows(IQueryable<ScopedUserRole> held)
    {
        var roleRows = from r in held join role in repository.QueryNoTracking<UserRole>() on r.UserRoleId equals role.Id select new RoleScopeRow { RoleId = r.Id, TeamId = r.TeamId, UserId = r.UserId, UserRoleId = r.UserRoleId, SpaceId = r.SpaceId, LimitedToProjects = r.LimitedToProjects, IsSpaceOwner = role.IsBuiltIn && role.Name == BuiltInRoles.SpaceOwner.Name, Kind = 0, ScopeId = 0 };
        var projectRows = from s in repository.QueryNoTracking<ScopedUserRoleProject>() join r in held on s.ScopedUserRoleId equals r.Id select new RoleScopeRow { RoleId = r.Id, TeamId = null, UserId = null, UserRoleId = 0, SpaceId = null, LimitedToProjects = false, IsSpaceOwner = false, Kind = 1, ScopeId = s.ProjectId };
        var groupRows = from s in repository.QueryNoTracking<ScopedUserRoleProjectGroup>() join r in held on s.ScopedUserRoleId equals r.Id select new RoleScopeRow { RoleId = r.Id, TeamId = null, UserId = null, UserRoleId = 0, SpaceId = null, LimitedToProjects = false, IsSpaceOwner = false, Kind = 2, ScopeId = s.ProjectGroupId };
        var environmentRows = from s in repository.QueryNoTracking<ScopedUserRoleEnvironment>() join r in held on s.ScopedUserRoleId equals r.Id select new RoleScopeRow { RoleId = r.Id, TeamId = null, UserId = null, UserRoleId = 0, SpaceId = null, LimitedToProjects = false, IsSpaceOwner = false, Kind = 3, ScopeId = s.EnvironmentId };

        return roleRows.Concat(projectRows).Concat(groupRows).Concat(environmentRows);
    }

    private static ScopedUserRoleWithScope ToRoleWithScope(IGrouping<int, RoleScopeRow> rows)
    {
        var held = rows.Single(r => r.Kind == 0);
        var role = new ScopedUserRole { Id = held.RoleId, TeamId = held.TeamId, UserId = held.UserId, UserRoleId = held.UserRoleId, SpaceId = held.SpaceId, LimitedToProjects = held.LimitedToProjects };

        return new ScopedUserRoleWithScope(role, new RoleScopeGrant(ScopeIds(rows, 1), ScopeIds(rows, 2), ScopeIds(rows, 3)) { LimitedToProjects = held.LimitedToProjects }) { IsSpaceOwner = held.IsSpaceOwner };
    }

    private static HashSet<int> ScopeIds(IEnumerable<RoleScopeRow> rows, int kind) => rows.Where(r => r.Kind == kind).Select(r => r.ScopeId).ToHashSet();

    private sealed class RoleScopeRow
    {
        public int RoleId { get; init; }
        public int? TeamId { get; init; }
        public int? UserId { get; init; }
        public int UserRoleId { get; init; }
        public int? SpaceId { get; init; }
        public bool LimitedToProjects { get; init; }
        public bool IsSpaceOwner { get; init; }
        public int Kind { get; init; }
        public int ScopeId { get; init; }
    }

    public async Task<List<int>> GetProjectScopeAsync(int scopedUserRoleId, CancellationToken ct = default)
    {
        return await repository.Query<ScopedUserRoleProject>(x => x.ScopedUserRoleId == scopedUserRoleId)
            .Select(x => x.ProjectId).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<int>> GetEnvironmentScopeAsync(int scopedUserRoleId, CancellationToken ct = default)
    {
        return await repository.Query<ScopedUserRoleEnvironment>(x => x.ScopedUserRoleId == scopedUserRoleId)
            .Select(x => x.EnvironmentId).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<int>> GetProjectGroupScopeAsync(int scopedUserRoleId, CancellationToken ct = default)
    {
        return await repository.Query<ScopedUserRoleProjectGroup>(x => x.ScopedUserRoleId == scopedUserRoleId)
            .Select(x => x.ProjectGroupId).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task AddAsync(ScopedUserRole scopedRole, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.InsertAsync(scopedRole, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public Task<bool> IsHeldByPersonAsync(int scopedUserRoleId, CancellationToken ct = default) => repository.QueryNoTracking<ScopedUserRole>(r => r.Id == scopedUserRoleId && r.UserId != null).AnyAsync(ct);

    public async Task DeleteAsync(int scopedUserRoleId, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRole>(x => x.Id == scopedUserRoleId && x.TeamId != null, ct).ConfigureAwait(false);
    }

    public async Task SetProjectScopeAsync(int scopedUserRoleId, List<int> projectIds, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRoleProject>(x => x.ScopedUserRoleId == scopedUserRoleId, ct).ConfigureAwait(false);

        var entities = projectIds.Distinct().Select(id => new ScopedUserRoleProject { ScopedUserRoleId = scopedUserRoleId, ProjectId = id }).ToList();

        if (entities.Count > 0)
            await repository.InsertAllAsync(entities, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task SetEnvironmentScopeAsync(int scopedUserRoleId, List<int> environmentIds, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRoleEnvironment>(x => x.ScopedUserRoleId == scopedUserRoleId, ct).ConfigureAwait(false);

        var entities = environmentIds.Distinct().Select(id => new ScopedUserRoleEnvironment { ScopedUserRoleId = scopedUserRoleId, EnvironmentId = id }).ToList();

        if (entities.Count > 0)
            await repository.InsertAllAsync(entities, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task SetProjectGroupScopeAsync(int scopedUserRoleId, List<int> projectGroupIds, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRoleProjectGroup>(x => x.ScopedUserRoleId == scopedUserRoleId, ct).ConfigureAwait(false);

        var entities = projectGroupIds.Distinct().Select(id => new ScopedUserRoleProjectGroup { ScopedUserRoleId = scopedUserRoleId, ProjectGroupId = id }).ToList();

        if (entities.Count > 0)
            await repository.InsertAllAsync(entities, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
