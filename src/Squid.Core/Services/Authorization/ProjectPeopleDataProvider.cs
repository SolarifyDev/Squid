using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// Who can see a project, asked from the project's side and in the database, so that a page costs the same however many people there are. It says for everybody at once what
/// <see cref="IAuthorizationService"/> decides for one person: a test asks both about every kind of caller, and a rule that changes there has to change here.
/// </summary>
public interface IProjectPeopleDataProvider : IScopedDependency
{
    /// <summary>One page, by name, of the accounts in use that see the project with the setting.</summary>
    Task<(List<ProjectPersonDto> People, int TotalCount)> GetPageAsync(Project project, ProjectAccess access, int skip, int take, CancellationToken ct);

    /// <summary>One page, by name, of those who see the project with one of the settings but not with the other, or with roles that count with only one of them.</summary>
    Task<(List<ProjectPersonDto> People, int TotalCount)> GetChangedPageAsync(Project project, ProjectAccess now, ProjectAccess then, int skip, int take, CancellationToken ct);

    /// <summary>Which of the people see the project with the setting.</summary>
    Task<HashSet<int>> GetSeeingAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>The roles that count on the project with the setting, for each of the people.</summary>
    Task<ILookup<int, ProjectAccessSourceDto>> GetSourcesAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct);
}

public sealed class ProjectPeopleDataProvider(IRepository repository) : IProjectPeopleDataProvider
{
    private sealed record Source(int UserId, int ScopedRoleId, int UserRoleId, string UserRoleName, int? SpaceId, int? TeamId, string TeamName, bool NamesTheProject);

    // Count only in a role held on every space, as AuthorizationService says.
    private static readonly string[] SystemOnly = Enum.GetValues<Permission>().Where(p => !p.CanApplyAtSpaceLevel()).Select(p => p.ToString()).ToArray();

    public Task<(List<ProjectPersonDto> People, int TotalCount)> GetPageAsync(Project project, ProjectAccess access, int skip, int take, CancellationToken ct) => PageAsync(SeeingIds(project, access), skip, take, ct);

    public Task<(List<ProjectPersonDto> People, int TotalCount)> GetChangedPageAsync(Project project, ProjectAccess now, ProjectAccess then, int skip, int take, CancellationToken ct)
    {
        var (seeNow, seeThen) = (SeeingIds(project, now), SeeingIds(project, then));
        var (countNow, countThen) = (Counting(project, now).Select(r => r.Id), Counting(project, then).Select(r => r.Id));
        var changing = HolderIds(Counting(project, now).Where(r => !countThen.Contains(r.Id))).Union(HolderIds(Counting(project, then).Where(r => !countNow.Contains(r.Id))));
        var changed = Accounts().Where(u => seeNow.Contains(u.Id) != seeThen.Contains(u.Id) || (changing.Contains(u.Id) && seeNow.Contains(u.Id))).Select(u => u.Id);

        return PageAsync(changed, skip, take, ct);
    }

    public async Task<HashSet<int>> GetSeeingAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct) => (await SeeingIds(project, access).Where(id => userIds.Contains(id)).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

    public async Task<ILookup<int, ProjectAccessSourceDto>> GetSourcesAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        var sources = await SourcesOf(project, access, userIds).ToListAsync(ct).ConfigureAwait(false);
        var scopedRoleIds = sources.Select(s => s.ScopedRoleId).Distinct().ToList();
        var userRoleIds = sources.Select(s => s.UserRoleId).Distinct().ToList();

        var environments = (await repository.QueryNoTracking<ScopedUserRoleEnvironment>(e => scopedRoleIds.Contains(e.ScopedUserRoleId)).ToListAsync(ct).ConfigureAwait(false)).ToLookup(e => e.ScopedUserRoleId, e => e.EnvironmentId);
        var permissions = (await repository.QueryNoTracking<UserRolePermission>(p => userRoleIds.Contains(p.UserRoleId)).ToListAsync(ct).ConfigureAwait(false)).ToLookup(p => p.UserRoleId, p => p.Permission);

        return sources.OrderBy(s => s.TeamId != null).ThenBy(s => s.ScopedRoleId).ToLookup(s => s.UserId, s => ToDto(s, environments[s.ScopedRoleId], permissions[s.UserRoleId]));
    }

    private static ProjectAccessSourceDto ToDto(Source source, IEnumerable<int> environmentIds, IEnumerable<string> permissions)
    {
        var allowed = permissions.Where(p => source.SpaceId == null || !SystemOnly.Contains(p)).Order(StringComparer.Ordinal).ToList();
        var administers = allowed.Contains(nameof(Permission.AdministerSystem));

        return new ProjectAccessSourceDto
        {
            Id = source.ScopedRoleId,
            UserRoleId = source.UserRoleId,
            UserRoleName = source.UserRoleName,
            TeamId = source.TeamId,
            TeamName = source.TeamName,
            NamesTheProject = source.NamesTheProject,
            EnvironmentIds = administers ? [] : environmentIds.Order().ToList(),
            Permissions = allowed
        };
    }

    private async Task<(List<ProjectPersonDto> People, int TotalCount)> PageAsync(IQueryable<int> userIds, int skip, int take, CancellationToken ct)
    {
        var people = Accounts().Where(u => userIds.Contains(u.Id));

        var totalCount = await people.CountAsync(ct).ConfigureAwait(false);
        var page = await people.OrderBy(u => u.DisplayName ?? u.UserName).ThenBy(u => u.Id).Skip(skip).Take(take).Select(u => new ProjectPersonDto { UserId = u.Id, Name = u.DisplayName ?? u.UserName, IsService = u.IsService }).ToListAsync(ct).ConfigureAwait(false);

        return (page, totalCount);
    }

    private IQueryable<UserAccount> Accounts() => repository.QueryNoTracking<UserAccount>(u => !u.IsDisabled && !u.IsSystem);

    private IQueryable<int> SeeingIds(Project project, ProjectAccess access)
    {
        var seeing = HolderIds(Counting(project, access).Where(r => Holding(Permission.ProjectView).Contains(r.UserRoleId) || Holding(Permission.AdministerSystem).Contains(r.UserRoleId) && r.SpaceId == null));

        return access == ProjectAccess.Open ? seeing.Union(MemberIds(project.SpaceId)) : seeing;
    }

    // What a role covers, as ResourceScopeRules says it. A private project is reached only by a role that names it, by the owners of its space and by system administrators.
    private IQueryable<ScopedUserRole> Counting(Project project, ProjectAccess access)
    {
        var projects = repository.QueryNoTracking<ScopedUserRoleProject>();
        var groups = repository.QueryNoTracking<ScopedUserRoleProjectGroup>();
        var environments = repository.QueryNoTracking<ScopedUserRoleEnvironment>();
        var spaceOwner = repository.QueryNoTracking<UserRole>(role => role.IsBuiltIn && role.Name == BuiltInRoles.SpaceOwner.Name).Select(role => role.Id);
        var administrators = Holding(Permission.AdministerSystem);
        var unlimited = Unlimited();
        var allowingSomething = repository.QueryNoTracking<UserRolePermission>();
        var isPrivate = access == ProjectAccess.Private;

        return repository.QueryNoTracking<ScopedUserRole>(r => r.SpaceId == null || r.SpaceId == project.SpaceId).Where(r => allowingSomething.Any(p => p.UserRoleId == r.UserRoleId && (r.SpaceId == null || !SystemOnly.Contains(p.Permission)))).Where(r =>
            (r.SpaceId == null && administrators.Contains(r.UserRoleId))
            || projects.Any(p => p.ScopedUserRoleId == r.Id && p.ProjectId == project.Id)
            || (!isPrivate && (unlimited.Any(u => u.Id == r.Id) || groups.Any(g => g.ScopedUserRoleId == r.Id && g.ProjectGroupId == project.ProjectGroupId)))
            || (isPrivate && spaceOwner.Contains(r.UserRoleId) && unlimited.Any(u => u.Id == r.Id) && !environments.Any(e => e.ScopedUserRoleId == r.Id)));
    }

    // Roles limited to no project and no group.
    private IQueryable<ScopedUserRole> Unlimited()
    {
        var projects = repository.QueryNoTracking<ScopedUserRoleProject>();
        var groups = repository.QueryNoTracking<ScopedUserRoleProjectGroup>();

        return repository.QueryNoTracking<ScopedUserRole>(r => !r.LimitedToProjects && !projects.Any(p => p.ScopedUserRoleId == r.Id) && !groups.Any(g => g.ScopedUserRoleId == r.Id));
    }

    // Who belongs to a team of the space, or holds a role in it through a team or on the space itself. Somebody given single projects only is a guest.
    private IQueryable<int> MemberIds(int spaceId)
    {
        var teams = repository.QueryNoTracking<Team>(t => t.SpaceId == spaceId).Select(t => t.Id);
        var throughTeams = repository.QueryNoTracking<ScopedUserRole>(r => r.SpaceId == spaceId && r.TeamId != null).Select(r => r.TeamId.Value);
        var inPerson = Unlimited().Where(r => r.SpaceId == spaceId && r.UserId != null).Select(r => r.UserId.Value);

        return repository.QueryNoTracking<TeamMember>(m => teams.Contains(m.TeamId) || throughTeams.Contains(m.TeamId)).Select(m => m.UserId).Union(inPerson);
    }

    private IQueryable<int> HolderIds(IQueryable<ScopedUserRole> held)
    {
        var inPerson = held.Where(r => r.UserId != null).Select(r => r.UserId.Value);
        var throughTeams = from r in held join m in repository.QueryNoTracking<TeamMember>() on r.TeamId equals m.TeamId select m.UserId;

        return inPerson.Union(throughTeams);
    }

    private IQueryable<Source> SourcesOf(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds)
    {
        var projects = repository.QueryNoTracking<ScopedUserRoleProject>(p => p.ProjectId == project.Id);

        var inPerson = from r in Counting(project, access)
                       join role in repository.QueryNoTracking<UserRole>() on r.UserRoleId equals role.Id
                       where r.UserId != null && userIds.Contains(r.UserId.Value)
                       select new { UserId = r.UserId.Value, r.Id, r.UserRoleId, role.Name, r.SpaceId, TeamId = (int?)null, TeamName = (string)null };

        var throughTeams = from r in Counting(project, access)
                           join role in repository.QueryNoTracking<UserRole>() on r.UserRoleId equals role.Id
                           join m in repository.QueryNoTracking<TeamMember>() on r.TeamId equals m.TeamId
                           join t in repository.QueryNoTracking<Team>() on m.TeamId equals t.Id
                           where userIds.Contains(m.UserId)
                           select new { m.UserId, r.Id, r.UserRoleId, role.Name, r.SpaceId, TeamId = (int?)t.Id, TeamName = t.Name };

        return inPerson.Concat(throughTeams).Select(s => new Source(s.UserId, s.Id, s.UserRoleId, s.Name, s.SpaceId, s.TeamId, s.TeamName, projects.Any(p => p.ScopedUserRoleId == s.Id)));
    }

    private IQueryable<int> Holding(Permission permission)
    {
        var name = permission.ToString();

        return repository.QueryNoTracking<UserRolePermission>(p => p.Permission == name).Select(p => p.UserRoleId);
    }
}
