using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// Who can see a project, asked from the project's side and in the database, so that a page costs the same however many people there are. It says for everybody at once what
/// <see cref="IAuthorizationService"/> decides for one person: a test asks both about every kind of caller, and a rule that changes there has to change here.
/// </summary>
public interface IProjectPeopleDataProvider : IScopedDependency
{
    /// <summary>One page, by name, or the one person asked about, of the accounts in use that see the project with the setting.</summary>
    Task<(List<ProjectPersonDto> People, int TotalCount)> GetPageAsync(Project project, ProjectAccess access, ProjectPeoplePagedRequest page, CancellationToken ct);

    /// <summary>One page, by name, or the one person asked about, of those who see the project with one of the settings but not with the other, or for other reasons.</summary>
    Task<(List<ProjectPersonDto> People, int TotalCount)> GetChangedPageAsync(Project project, ProjectAccess now, ProjectAccess then, ProjectPeoplePagedRequest page, CancellationToken ct);

    /// <summary>Why each of the people sees the project with the setting; no reason for whoever does not.</summary>
    Task<Dictionary<int, ProjectAccessReasons>> GetReasonsAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>
    /// One page of the accounts in use and the teams that a project of the space can be shared with: those of the space whose name contains the keyword, and whoever has it as their user name, who comes
    /// first. Nothing tells that a user name belongs to an account that is not in use, or that only a part of one was given.
    /// </summary>
    Task<(List<ProjectAccessCandidateDto> Candidates, int TotalCount)> GetCandidatesPageAsync(int spaceId, string keyword, int skip, int take, CancellationToken ct);
}

/// <summary>The roles that count on a project for one person, and what being a member of its space adds to them.</summary>
public sealed record ProjectAccessReasons(List<ProjectAccessSourceDto> Roles, List<string> AsMember)
{
    public bool Sees => AsMember.Contains(nameof(Permission.ProjectView)) || Roles.Any(role => ProjectPeopleDataProvider.Allows(role, nameof(Permission.ProjectView)));
}

public sealed class ProjectPeopleDataProvider(IRepository repository) : IProjectPeopleDataProvider
{
    private sealed record Source(int UserId, int ScopedRoleId, int UserRoleId, string UserRoleName, int? SpaceId, int? TeamId, string TeamName, bool NamesTheProject);

    private static readonly string[] OpenPermissions = AuthorizationService.OpenProjectPermissions.Select(p => p.ToString()).ToArray();

    // Count only in a role held on every space, as AuthorizationService says.
    private static readonly string[] SystemOnly = Enum.GetValues<Permission>().Where(p => !p.CanApplyAtSpaceLevel()).Select(p => p.ToString()).ToArray();

    public Task<(List<ProjectPersonDto> People, int TotalCount)> GetPageAsync(Project project, ProjectAccess access, ProjectPeoplePagedRequest page, CancellationToken ct) => PageAsync(SeeingIds(project, access), page, ct);

    public Task<(List<ProjectPersonDto> People, int TotalCount)> GetChangedPageAsync(Project project, ProjectAccess now, ProjectAccess then, ProjectPeoplePagedRequest page, CancellationToken ct)
    {
        var (seeNow, seeThen) = (SeeingIds(project, now), SeeingIds(project, then));
        var (countNow, countThen) = (Counting(project, now).Select(r => r.Id), Counting(project, then).Select(r => r.Id));
        var changing = HolderIds(Counting(project, now).Where(r => !countThen.Contains(r.Id))).Union(HolderIds(Counting(project, then).Where(r => !countNow.Contains(r.Id))));
        var (moreNow, moreThen) = (MoreAsMemberIds(project, now), MoreAsMemberIds(project, then));
        var changed = Accounts().Where(u => seeNow.Contains(u.Id) != seeThen.Contains(u.Id) || moreNow.Contains(u.Id) != moreThen.Contains(u.Id) || (changing.Contains(u.Id) && seeNow.Contains(u.Id))).Select(u => u.Id);

        return PageAsync(changed, page, ct);
    }

    public async Task<Dictionary<int, ProjectAccessReasons>> GetReasonsAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        var roles = await GetRolesAsync(project, access, userIds, ct).ConfigureAwait(false);
        var members = access == ProjectAccess.Open ? await MemberIds(project.SpaceId).Where(id => userIds.Contains(id)).ToListAsync(ct).ConfigureAwait(false) : [];

        return userIds.ToDictionary(id => id, id => new ProjectAccessReasons(roles[id].ToList(), members.Contains(id) ? OpenPermissions.Where(p => !roles[id].Any(role => role.AllEnvironments && Allows(role, p))).ToList() : []));
    }

    public async Task<(List<ProjectAccessCandidateDto> Candidates, int TotalCount)> GetCandidatesPageAsync(int spaceId, string keyword, int skip, int take, CancellationToken ct)
    {
        var text = (keyword ?? string.Empty).Trim();
        var (part, userName) = (text.ToLowerInvariant(), text.ToUpperInvariant());
        var members = MemberIds(spaceId);

        // An account made without a name is called by its user name, often an e-mail address: neither shown nor to be guessed letter by letter.
        var people = from u in Accounts()
                     let at = u.DisplayName.IndexOf("@")
                     let name = at > 0 && !u.DisplayName.Contains(" ") ? u.DisplayName.Substring(0, at) : u.DisplayName
                     let inSpace = members.Contains(u.Id)
                     where u.NormalizedUserName == userName || (inSpace && name.ToLower().Contains(part))
                     select new { UserId = (int?)u.Id, TeamId = (int?)null, Name = name, u.IsService, InSpace = inSpace, ByUserName = u.NormalizedUserName == userName };

        var teams = repository.QueryNoTracking<Team>(t => t.SpaceId == spaceId && t.Name.ToLower().Contains(part)).Select(t => new { UserId = (int?)null, TeamId = (int?)t.Id, t.Name, IsService = false, InSpace = true, ByUserName = false });
        var found = people.Concat(teams);

        var totalCount = await found.CountAsync(ct).ConfigureAwait(false);
        var shown = await found.OrderByDescending(c => c.ByUserName).ThenBy(c => c.Name).ThenBy(c => c.TeamId).ThenBy(c => c.UserId).Skip(skip).Take(take).Select(c => new ProjectAccessCandidateDto { UserId = c.UserId, TeamId = c.TeamId, Name = c.Name, IsService = c.IsService, InSpace = c.InSpace }).ToListAsync(ct).ConfigureAwait(false);

        return (shown, totalCount);
    }

    internal static bool Allows(ProjectAccessSourceDto role, string permission) => role.Permissions.Contains(permission) || role.Permissions.Contains(nameof(Permission.AdministerSystem));

    private async Task<ILookup<int, ProjectAccessSourceDto>> GetRolesAsync(Project project, ProjectAccess access, IReadOnlyCollection<int> userIds, CancellationToken ct)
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

    private async Task<(List<ProjectPersonDto> People, int TotalCount)> PageAsync(IQueryable<int> userIds, ProjectPeoplePagedRequest page, CancellationToken ct)
    {
        var people = Accounts().Where(u => userIds.Contains(u.Id) && (page.UserId == null || u.Id == page.UserId));

        var totalCount = await people.CountAsync(ct).ConfigureAwait(false);
        var shown = await people.OrderBy(u => u.DisplayName ?? u.UserName).ThenBy(u => u.Id).Skip(page.Skip).Take(page.Take).Select(u => new ProjectPersonDto { UserId = u.Id, Name = u.DisplayName ?? u.UserName, IsService = u.IsService }).ToListAsync(ct).ConfigureAwait(false);

        return (shown, totalCount);
    }

    private IQueryable<UserAccount> Accounts() => repository.QueryNoTracking<UserAccount>(u => !u.IsDisabled && !u.IsSystem);

    private IQueryable<int> SeeingIds(Project project, ProjectAccess access)
    {
        var seeing = AllowedIds(project, access, Permission.ProjectView);

        return access == ProjectAccess.Open ? seeing.Union(MemberIds(project.SpaceId)) : seeing;
    }

    // Members of whom no role allows, in every environment, all that an open project allows them. Two roles for some environments each leave out those that are made later.
    private IQueryable<int> MoreAsMemberIds(Project project, ProjectAccess access)
    {
        if (access != ProjectAccess.Open) return Accounts().Where(_ => false).Select(u => u.Id);

        var allowedAll = AuthorizationService.OpenProjectPermissions.Select(permission => AllowedEverywhereIds(project, access, permission)).Aggregate((some, more) => some.Intersect(more));

        return MemberIds(project.SpaceId).Except(allowedAll);
    }

    // Whose roles allow it on the project, in some environment at least.
    private IQueryable<int> AllowedIds(Project project, ProjectAccess access, Permission permission) => HolderIds(Counting(project, access).Where(r => Holding(permission).Contains(r.UserRoleId) || (Holding(Permission.AdministerSystem).Contains(r.UserRoleId) && r.SpaceId == null)));

    private IQueryable<int> AllowedEverywhereIds(Project project, ProjectAccess access, Permission permission)
    {
        var limited = repository.QueryNoTracking<ScopedUserRoleEnvironment>().Select(e => e.ScopedUserRoleId);

        return HolderIds(Counting(project, access).Where(r => (Holding(permission).Contains(r.UserRoleId) && !limited.Contains(r.Id)) || (Holding(Permission.AdministerSystem).Contains(r.UserRoleId) && r.SpaceId == null)));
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
        var isPrivate = access == ProjectAccess.Private;

        return repository.QueryNoTracking<ScopedUserRole>(r => r.SpaceId == null || r.SpaceId == project.SpaceId).Where(r =>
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
