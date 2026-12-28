using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Events;
using Squid.Core.Services.Teams.Exceptions;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Models.Events;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// The roles people and teams hold on one project. Whoever changes them decides, in every environment, who gets into the project, gives no more than they hold and leaves an owner behind. Each
/// change is one step with its line in the project's history.
/// </summary>
public interface IProjectRoleService : IScopedDependency
{
    Task<PagedResult<ProjectRoleDto>> ListAsync(int projectId, PagedRequest page, CancellationToken ct);

    Task<List<ProjectRoleDto>> AddAsync(AddProjectRolesCommand command, CancellationToken ct);

    Task<ProjectRoleDto> UpdateAsync(UpdateProjectRoleCommand command, CancellationToken ct);

    Task DeleteAsync(int projectId, int projectRoleId, CancellationToken ct);

    /// <summary>
    /// Makes the person owner of a project that was just created for them, in the environments given or, with null, in every one. Not a person's decision about somebody else, so nobody's rights are
    /// asked for, and it belongs into the transaction that creates the project. An account that is no person's, or not in use, is given nothing.
    /// </summary>
    Task MakeOwnerAsync(Project project, int userId, List<int> environmentIds, CancellationToken ct);

    /// <summary>Whether the account can own a project: a person's, and in use.</summary>
    Task<bool> CanOwnAsync(int userId, CancellationToken ct);
}

public sealed class ProjectRoleService(IProjectRoleDataProvider projectRoles, IScopedUserRoleDataProvider scopedUserRoles, IUserRoleDataProvider userRoles, IProjectDataProvider projects, IResourceScopeResolverRegistry resourceScopeResolvers, IRoleGivingGuard roleGiving, IRoleGivingTransaction roleGivingTransaction, IEventService events, IUnitOfWork unitOfWork) : IProjectRoleService
{
    private sealed record OnProject(List<int> ProjectIds, List<int> EnvironmentIds) : IRoleScope
    {
        public List<int> ProjectGroupIds => [];
    }

    private sealed record Settings(int UserRoleId, bool AllEnvironments, List<int> EnvironmentIds) : IProjectRoleSettings;

    public async Task<PagedResult<ProjectRoleDto>> ListAsync(int projectId, PagedRequest page, CancellationToken ct)
    {
        var project = await LoadProjectAsync(projectId, ct).ConfigureAwait(false);
        var (items, totalCount) = await projectRoles.GetPageAsync(project.SpaceId, projectId, page.Skip, page.Take, ct).ConfigureAwait(false);

        return new PagedResult<ProjectRoleDto> { Items = items, TotalCount = totalCount };
    }

    public Task<List<ProjectRoleDto>> AddAsync(AddProjectRolesCommand command, CancellationToken ct) => roleGivingTransaction.RunAsync(() => GiveAsync(command, ct), ct);

    public Task<ProjectRoleDto> UpdateAsync(UpdateProjectRoleCommand command, CancellationToken ct) => roleGivingTransaction.RunAsync(() => ChangeAsync(command, ct), ct);

    public Task DeleteAsync(int projectId, int projectRoleId, CancellationToken ct) => roleGivingTransaction.RunAsync(() => TakeAwayAsync(projectId, projectRoleId, ct), ct);

    public Task<bool> CanOwnAsync(int userId, CancellationToken ct) => projectRoles.CanOwnAsync(userId, ct);

    public async Task MakeOwnerAsync(Project project, int userId, List<int> environmentIds, CancellationToken ct)
    {
        if (!await CanOwnAsync(userId, ct).ConfigureAwait(false)) return;

        var owner = await userRoles.GetBuiltInAsync(BuiltInRoles.ProjectOwner, ct).ConfigureAwait(false);

        await WriteAsync(new ScopedUserRole { UserId = userId }, project, new Settings(owner.Id, environmentIds == null, environmentIds), ct).ConfigureAwait(false);

        var given = await projectRoles.GetHeldAsync(project.SpaceId, project.Id, owner.Id, [userId], [], ct).ConfigureAwait(false);

        await RecordAsync(project, given.Select(role => ChangeOf(role, null, Describe(role))).ToList(), ct).ConfigureAwait(false);
    }

    private async Task<List<ProjectRoleDto>> GiveAsync(AddProjectRolesCommand command, CancellationToken ct)
    {
        var userIds = (command.UserIds ?? []).Distinct().ToList();
        var teamIds = (command.TeamIds ?? []).Distinct().ToList();

        var project = await LoadManagedProjectAsync(command.ProjectId, ct).ConfigureAwait(false);
        await EnsureMayGiveAsync(project, command, ct).ConfigureAwait(false);
        await EnsurePeopleExistAsync(userIds, ct).ConfigureAwait(false);
        await EnsureTeamsAreOfSpaceAsync(teamIds, project.SpaceId, ct).ConfigureAwait(false);
        await EnsureNotHeldAsync(project, command.UserRoleId, userIds, teamIds, null, ct).ConfigureAwait(false);

        foreach (var userId in userIds) await WriteAsync(new ScopedUserRole { UserId = userId }, project, command, ct).ConfigureAwait(false);
        foreach (var teamId in teamIds) await WriteAsync(new ScopedUserRole { TeamId = teamId }, project, command, ct).ConfigureAwait(false);

        var given = await projectRoles.GetHeldAsync(project.SpaceId, project.Id, command.UserRoleId, userIds, teamIds, ct).ConfigureAwait(false);

        await RecordAsync(project, given.Select(role => ChangeOf(role, null, Describe(role))).ToList(), ct).ConfigureAwait(false);

        return given;
    }

    private async Task<ProjectRoleDto> ChangeAsync(UpdateProjectRoleCommand command, CancellationToken ct)
    {
        var project = await LoadManagedProjectAsync(command.ProjectId, ct).ConfigureAwait(false);
        var before = await LoadAsync(project, command.ProjectRoleId, ct).ConfigureAwait(false);

        await EnsureMayGiveAsync(project, command, ct).ConfigureAwait(false);
        await EnsureNotHeldAsync(project, command.UserRoleId, before.UserId is { } userId ? [userId] : [], before.TeamId is { } teamId ? [teamId] : [], before.Id, ct).ConfigureAwait(false);

        await KeepAnOwnerAsync(project, async () =>
        {
            await projectRoles.SetUserRoleAsync(before.Id, command.UserRoleId, ct).ConfigureAwait(false);
            await scopedUserRoles.SetEnvironmentScopeAsync(before.Id, EnvironmentsOf(command), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var after = await LoadAsync(project, before.Id, ct).ConfigureAwait(false);

        if (Describe(before) != Describe(after)) await RecordAsync(project, [ChangeOf(after, Describe(before), Describe(after))], ct).ConfigureAwait(false);

        return after;
    }

    private async Task<bool> TakeAwayAsync(int projectId, int projectRoleId, CancellationToken ct)
    {
        var project = await LoadManagedProjectAsync(projectId, ct).ConfigureAwait(false);
        var role = await LoadAsync(project, projectRoleId, ct).ConfigureAwait(false);

        await KeepAnOwnerAsync(project, () => projectRoles.DeleteAsync(role.Id, ct), ct).ConfigureAwait(false);
        await RecordAsync(project, [ChangeOf(role, Describe(role), null)], ct).ConfigureAwait(false);

        return true;
    }

    // Taking away is never refused by the rule about giving, so deciding about the whole project is asked for here, before anything else is said about it.
    private async Task<Project> LoadManagedProjectAsync(int projectId, CancellationToken ct)
    {
        var project = await LoadProjectAsync(projectId, ct).ConfigureAwait(false);

        await roleGiving.EnsureMayChangeAccessAsync(projectId, project.SpaceId, ProjectAccess.FollowsSpace, ct).ConfigureAwait(false);

        return project;
    }

    private async Task<Project> LoadProjectAsync(int projectId, CancellationToken ct) => await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Project", projectId);

    private async Task<ProjectRoleDto> LoadAsync(Project project, int projectRoleId, CancellationToken ct) => await projectRoles.GetAsync(project.SpaceId, project.Id, projectRoleId, ct).ConfigureAwait(false) ?? throw new ScopedUserRoleNotFoundException(projectRoleId);

    private async Task EnsureMayGiveAsync(Project project, IProjectRoleSettings settings, CancellationToken ct)
    {
        var role = await userRoles.GetByIdAsync(settings.UserRoleId, ct).ConfigureAwait(false) ?? throw new UserRoleNotFoundException(settings.UserRoleId);

        await EnsureIsForProjectsAsync(role, ct).ConfigureAwait(false);
        await EnsureEnvironmentsExistAsync(EnvironmentsOf(settings), project.SpaceId, ct).ConfigureAwait(false);
        await roleGiving.EnsureMayGiveOnProjectAsync(role, project.SpaceId, ScopeOf(project, settings), ct).ConfigureAwait(false);
    }

    // Owning a space is not a role for one project, and nobody holds it in person: whoever lists the owners of a space, on any server version, goes by teams.
    private async Task EnsureIsForProjectsAsync(UserRole role, CancellationToken ct)
    {
        var permissions = await userRoles.GetPermissionsAsync(role.Id, ct).ConfigureAwait(false);

        if (!IsForProjects(role, permissions))
            throw new RoleNotForProjectsException(role.Name);
    }

    public static bool IsForProjects(UserRole role, IEnumerable<string> permissions) => !BuiltInRoles.IsSpaceOwner(role) && !permissions.Any(name => Enum.TryParse<Permission>(name, out var permission) && permission.GetScope() == PermissionScope.SystemOnly);

    private async Task EnsureEnvironmentsExistAsync(List<int> environmentIds, int spaceId, CancellationToken ct)
    {
        if (environmentIds.Count == 0) return;

        var found = (await resourceScopeResolvers.Get(ResourceKind.Environment).LocateAsync(environmentIds, ct).ConfigureAwait(false)).Where(e => e.SpaceId == spaceId).Select(e => e.Id).ToHashSet();

        if (environmentIds.Any(id => !found.Contains(id)))
            throw new DeploymentEntityNotFoundException("Environment", environmentIds.First(id => !found.Contains(id)));
    }

    private async Task EnsurePeopleExistAsync(List<int> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0) return;

        var found = await projectRoles.GetPeopleAsync(userIds, ct).ConfigureAwait(false);

        if (found.Count < userIds.Count)
            throw new UserNotFoundException(userIds.First(id => !found.ContainsKey(id)));
    }

    // A team of another space is answered like one that does not exist.
    private async Task EnsureTeamsAreOfSpaceAsync(List<int> teamIds, int spaceId, CancellationToken ct)
    {
        if (teamIds.Count == 0) return;

        var found = (await resourceScopeResolvers.Get(ResourceKind.Team).LocateAsync(teamIds, ct).ConfigureAwait(false)).Where(team => RoleAssignmentSpaceRule.Allows(team.SpaceId ?? 0, spaceId)).Select(team => team.Id).ToHashSet();

        if (found.Count < teamIds.Count)
            throw new TeamNotFoundException(teamIds.First(id => !found.Contains(id)));
    }

    private async Task EnsureNotHeldAsync(Project project, int userRoleId, List<int> userIds, List<int> teamIds, int? except, CancellationToken ct)
    {
        var held = (await projectRoles.GetHeldAsync(project.SpaceId, project.Id, userRoleId, userIds, teamIds, ct).ConfigureAwait(false)).FirstOrDefault(role => role.Id != except);

        if (held != null)
            throw new ProjectRoleAlreadyHeldException(held.HolderName, held.UserRoleName);
    }

    // Limited to projects from the start, so that losing the project from its list leaves it covering none instead of all.
    private async Task WriteAsync(ScopedUserRole held, Project project, IProjectRoleSettings settings, CancellationToken ct)
    {
        held.UserRoleId = settings.UserRoleId;
        held.SpaceId = project.SpaceId;
        held.LimitedToProjects = true;

        await scopedUserRoles.AddAsync(held, ct: ct).ConfigureAwait(false);
        await scopedUserRoles.SetProjectScopeAsync(held.Id, [project.Id], ct).ConfigureAwait(false);
        await scopedUserRoles.SetEnvironmentScopeAsync(held.Id, EnvironmentsOf(settings), ct).ConfigureAwait(false);
    }

    // A project that has no owner of its own is looked after by the owners of its space and stays that way.
    private async Task KeepAnOwnerAsync(Project project, Func<Task> change, CancellationToken ct)
    {
        var hadOwner = await projectRoles.HasOwnerAsync(project.SpaceId, project.Id, ct).ConfigureAwait(false);

        await change().ConfigureAwait(false);

        if (hadOwner && !await projectRoles.HasOwnerAsync(project.SpaceId, project.Id, ct).ConfigureAwait(false))
            throw new LastProjectOwnerException(project.Id);
    }

    private static OnProject ScopeOf(Project project, IProjectRoleSettings settings) => new([project.Id], EnvironmentsOf(settings));

    private static List<int> EnvironmentsOf(IProjectRoleSettings settings) => settings.AllEnvironments ? [] : settings.EnvironmentIds.Distinct().ToList();

    private static DocumentFieldChange ChangeOf(ProjectRoleDto role, string before, string after) => new() { Field = $"Access of {(role.UserId != null ? "user" : "team")} {role.HolderName}", OldValue = before, NewValue = after };

    private static string Describe(ProjectRoleDto role) => role.AllEnvironments ? role.UserRoleName : $"{role.UserRoleName}, only in environments {string.Join(", ", role.EnvironmentIds)}";

    // An ordinary change of the project, which every server version and page can show.
    private async Task RecordAsync(Project project, List<DocumentFieldChange> changes, CancellationToken ct)
    {
        await events.RecordAsync(new RecordEventRequest
        {
            Category = EventCategory.DocumentModified,
            SpaceId = project.SpaceId,
            ProjectId = project.Id,
            DocumentId = project.Id,
            References = new DocumentEventReferences { DocumentType = nameof(Project), Name = project.Name, DocumentId = project.Id, Changes = changes }
        }, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
