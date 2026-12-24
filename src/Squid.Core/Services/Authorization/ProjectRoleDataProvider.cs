using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;

namespace Squid.Core.Services.Authorization;

/// <summary>The roles held on one project alone. A role that also reaches other projects, a group or the whole space is managed with its team and never found here.</summary>
public interface IProjectRoleDataProvider : IScopedDependency
{
    Task<(List<ProjectRoleDto> Items, int TotalCount)> GetPageAsync(int spaceId, int projectId, int skip, int take, CancellationToken ct);

    Task<ProjectRoleDto> GetAsync(int spaceId, int projectId, int projectRoleId, CancellationToken ct);

    /// <summary>Those of the people and teams who hold the role on the project already.</summary>
    Task<List<ProjectRoleDto>> GetHeldAsync(int spaceId, int projectId, int userRoleId, IReadOnlyCollection<int> userIds, IReadOnlyCollection<int> teamIds, CancellationToken ct);

    /// <summary>Whether somebody who can sign in decides, in every environment, who gets into the project, through a role on it alone.</summary>
    Task<bool> HasOwnerAsync(int spaceId, int projectId, CancellationToken ct);

    /// <summary>The names of those of the people who can be given a role: accounts that are in use.</summary>
    Task<Dictionary<int, string>> GetPeopleAsync(IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>Whether the account can own a project: a person who can sign in, as <see cref="HasOwnerAsync"/> counts them.</summary>
    Task<bool> CanOwnAsync(int userId, CancellationToken ct);

    Task SetUserRoleAsync(int projectRoleId, int userRoleId, CancellationToken ct);

    Task DeleteAsync(int projectRoleId, CancellationToken ct);
}

public sealed class ProjectRoleDataProvider(IRepository repository) : IProjectRoleDataProvider
{
    public async Task<(List<ProjectRoleDto> Items, int TotalCount)> GetPageAsync(int spaceId, int projectId, int skip, int take, CancellationToken ct)
    {
        var held = OnProjectAlone(spaceId, projectId);

        var totalCount = await held.CountAsync(ct).ConfigureAwait(false);
        var items = await ReadAsync(held.OrderBy(r => r.Id).Skip(skip).Take(take), ct).ConfigureAwait(false);

        return (items, totalCount);
    }

    public async Task<ProjectRoleDto> GetAsync(int spaceId, int projectId, int projectRoleId, CancellationToken ct) => (await ReadAsync(OnProjectAlone(spaceId, projectId).Where(r => r.Id == projectRoleId), ct).ConfigureAwait(false)).SingleOrDefault();

    public Task<List<ProjectRoleDto>> GetHeldAsync(int spaceId, int projectId, int userRoleId, IReadOnlyCollection<int> userIds, IReadOnlyCollection<int> teamIds, CancellationToken ct) => ReadAsync(OnProjectAlone(spaceId, projectId).Where(r => r.UserRoleId == userRoleId && ((r.UserId != null && userIds.Contains(r.UserId.Value)) || (r.TeamId != null && teamIds.Contains(r.TeamId.Value)))), ct);

    public Task<bool> HasOwnerAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var deciding = repository.QueryNoTracking<UserRolePermission>(p => p.Permission == nameof(Permission.ProjectAccessEdit)).Select(p => p.UserRoleId);
        var environments = repository.QueryNoTracking<ScopedUserRoleEnvironment>();
        var people = PeopleWhoCanSignIn();
        var members = repository.QueryNoTracking<TeamMember>();

        return OnProjectAlone(spaceId, projectId)
            .Where(r => deciding.Contains(r.UserRoleId) && !environments.Any(e => e.ScopedUserRoleId == r.Id))
            .AnyAsync(r => people.Any(u => u.Id == r.UserId || members.Any(m => m.TeamId == r.TeamId && m.UserId == u.Id)), ct);
    }

    public Task<Dictionary<int, string>> GetPeopleAsync(IReadOnlyCollection<int> userIds, CancellationToken ct) => repository.QueryNoTracking<UserAccount>(u => userIds.Contains(u.Id) && !u.IsDisabled && !u.IsSystem).ToDictionaryAsync(u => u.Id, u => u.DisplayName ?? u.UserName, ct);

    public Task<bool> CanOwnAsync(int userId, CancellationToken ct) => PeopleWhoCanSignIn().AnyAsync(u => u.Id == userId, ct);

    private IQueryable<UserAccount> PeopleWhoCanSignIn() => repository.QueryNoTracking<UserAccount>(u => !u.IsDisabled && !u.IsService && !u.IsSystem);

    public Task SetUserRoleAsync(int projectRoleId, int userRoleId, CancellationToken ct) => repository.ExecuteUpdateAsync<ScopedUserRole>(r => r.Id == projectRoleId, set => set.SetProperty(r => r.UserRoleId, userRoleId), ct);

    public Task DeleteAsync(int projectRoleId, CancellationToken ct) => repository.ExecuteDeleteAsync<ScopedUserRole>(r => r.Id == projectRoleId, ct);

    private IQueryable<ScopedUserRole> OnProjectAlone(int spaceId, int projectId)
    {
        var projects = repository.QueryNoTracking<ScopedUserRoleProject>();
        var groups = repository.QueryNoTracking<ScopedUserRoleProjectGroup>();

        return repository.QueryNoTracking<ScopedUserRole>(r => r.SpaceId == spaceId && projects.Any(p => p.ScopedUserRoleId == r.Id && p.ProjectId == projectId) && !projects.Any(p => p.ScopedUserRoleId == r.Id && p.ProjectId != projectId) && !groups.Any(g => g.ScopedUserRoleId == r.Id));
    }

    // Two queries however many roles there are: who holds which role, and in which environments.
    private async Task<List<ProjectRoleDto>> ReadAsync(IQueryable<ScopedUserRole> held, CancellationToken ct)
    {
        var people = repository.QueryNoTracking<UserAccount>();
        var teams = repository.QueryNoTracking<Team>();
        var userRoles = repository.QueryNoTracking<UserRole>();

        var roles = await held.OrderBy(r => r.Id).Select(r => new ProjectRoleDto
        {
            Id = r.Id,
            UserId = r.UserId,
            TeamId = r.TeamId,
            HolderName = r.UserId != null ? people.Where(u => u.Id == r.UserId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefault() : teams.Where(t => t.Id == r.TeamId).Select(t => t.Name).FirstOrDefault(),
            UserRoleId = r.UserRoleId,
            UserRoleName = userRoles.Where(role => role.Id == r.UserRoleId).Select(role => role.Name).FirstOrDefault()
        }).ToListAsync(ct).ConfigureAwait(false);

        var ids = roles.Select(r => r.Id).ToList();
        var environments = await repository.QueryNoTracking<ScopedUserRoleEnvironment>(e => ids.Contains(e.ScopedUserRoleId)).ToListAsync(ct).ConfigureAwait(false);

        foreach (var role in roles) role.EnvironmentIds = environments.Where(e => e.ScopedUserRoleId == role.Id).Select(e => e.EnvironmentId).Order().ToList();

        return roles;
    }
}
