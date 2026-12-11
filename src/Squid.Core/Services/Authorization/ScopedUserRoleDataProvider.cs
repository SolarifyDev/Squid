using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Core.Services.Authorization;

public interface IScopedUserRoleDataProvider : IScopedDependency
{
    Task<List<ScopedUserRole>> GetByTeamIdsAsync(List<int> teamIds, CancellationToken ct = default);
    Task<PagedResult<ScopedUserRole>> GetPageByTeamIdAsync(int teamId, int skip, int take, CancellationToken ct = default);

    /// <summary>The scoped roles of the teams together with each role's project, project group and environment scope, in ONE query.</summary>
    Task<List<ScopedUserRoleWithScope>> GetWithScopesByTeamIdsAsync(List<int> teamIds, CancellationToken ct = default);
    Task<List<int>> GetProjectScopeAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task<List<int>> GetEnvironmentScopeAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task<List<int>> GetProjectGroupScopeAsync(int scopedUserRoleId, CancellationToken ct = default);
    Task AddAsync(ScopedUserRole scopedRole, bool forceSave = true, CancellationToken ct = default);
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

    private IQueryable<ScopedUserRole> OfTeams(List<int> teamIds) => repository.Query<ScopedUserRole>(x => teamIds.Contains(x.TeamId));

    public async Task<List<ScopedUserRoleWithScope>> GetWithScopesByTeamIdsAsync(List<int> teamIds, CancellationToken ct = default)
    {
        var rows = await QueryRoleAndScopeRows(teamIds).ToListAsync(ct).ConfigureAwait(false);

        return rows.GroupBy(r => r.RoleId).Select(ToRoleWithScope).ToList();
    }

    // One UNION ALL: a row per role (Kind 0) plus a row per scope entry (1 project, 2 project group, 3 environment).
    private IQueryable<RoleScopeRow> QueryRoleAndScopeRows(List<int> teamIds)
    {
        var roles = repository.QueryNoTracking<ScopedUserRole>(r => teamIds.Contains(r.TeamId));

        var roleRows = roles.Select(r => new RoleScopeRow { RoleId = r.Id, TeamId = r.TeamId, UserRoleId = r.UserRoleId, SpaceId = r.SpaceId, Kind = 0, ScopeId = 0 });
        var projectRows = from s in repository.QueryNoTracking<ScopedUserRoleProject>() join r in roles on s.ScopedUserRoleId equals r.Id select new RoleScopeRow { RoleId = r.Id, TeamId = r.TeamId, UserRoleId = r.UserRoleId, SpaceId = r.SpaceId, Kind = 1, ScopeId = s.ProjectId };
        var groupRows = from s in repository.QueryNoTracking<ScopedUserRoleProjectGroup>() join r in roles on s.ScopedUserRoleId equals r.Id select new RoleScopeRow { RoleId = r.Id, TeamId = r.TeamId, UserRoleId = r.UserRoleId, SpaceId = r.SpaceId, Kind = 2, ScopeId = s.ProjectGroupId };
        var environmentRows = from s in repository.QueryNoTracking<ScopedUserRoleEnvironment>() join r in roles on s.ScopedUserRoleId equals r.Id select new RoleScopeRow { RoleId = r.Id, TeamId = r.TeamId, UserRoleId = r.UserRoleId, SpaceId = r.SpaceId, Kind = 3, ScopeId = s.EnvironmentId };

        return roleRows.Concat(projectRows).Concat(groupRows).Concat(environmentRows);
    }

    private static ScopedUserRoleWithScope ToRoleWithScope(IGrouping<int, RoleScopeRow> rows)
    {
        var first = rows.First();
        var role = new ScopedUserRole { Id = first.RoleId, TeamId = first.TeamId, UserRoleId = first.UserRoleId, SpaceId = first.SpaceId };

        return new ScopedUserRoleWithScope(role, new RoleScopeGrant(ScopeIds(rows, 1), ScopeIds(rows, 2), ScopeIds(rows, 3)));
    }

    private static HashSet<int> ScopeIds(IEnumerable<RoleScopeRow> rows, int kind) => rows.Where(r => r.Kind == kind).Select(r => r.ScopeId).ToHashSet();

    private sealed class RoleScopeRow
    {
        public int RoleId { get; init; }
        public int TeamId { get; init; }
        public int UserRoleId { get; init; }
        public int? SpaceId { get; init; }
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

    public async Task DeleteAsync(int scopedUserRoleId, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRole>(x => x.Id == scopedUserRoleId, ct).ConfigureAwait(false);
    }

    public async Task SetProjectScopeAsync(int scopedUserRoleId, List<int> projectIds, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRoleProject>(x => x.ScopedUserRoleId == scopedUserRoleId, ct).ConfigureAwait(false);

        var entities = projectIds.Select(id => new ScopedUserRoleProject { ScopedUserRoleId = scopedUserRoleId, ProjectId = id }).ToList();

        if (entities.Count > 0)
            await repository.InsertAllAsync(entities, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task SetEnvironmentScopeAsync(int scopedUserRoleId, List<int> environmentIds, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRoleEnvironment>(x => x.ScopedUserRoleId == scopedUserRoleId, ct).ConfigureAwait(false);

        var entities = environmentIds.Select(id => new ScopedUserRoleEnvironment { ScopedUserRoleId = scopedUserRoleId, EnvironmentId = id }).ToList();

        if (entities.Count > 0)
            await repository.InsertAllAsync(entities, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task SetProjectGroupScopeAsync(int scopedUserRoleId, List<int> projectGroupIds, CancellationToken ct = default)
    {
        await repository.ExecuteDeleteAsync<ScopedUserRoleProjectGroup>(x => x.ScopedUserRoleId == scopedUserRoleId, ct).ConfigureAwait(false);

        var entities = projectGroupIds.Select(id => new ScopedUserRoleProjectGroup { ScopedUserRoleId = scopedUserRoleId, ProjectGroupId = id }).ToList();

        if (entities.Count > 0)
            await repository.InsertAllAsync(entities, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
