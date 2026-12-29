using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Core.Services.Authorization;

/// <summary>Who can see a project and why, and what another setting of who it is open to would change.</summary>
public interface IProjectPeopleService : IScopedDependency
{
    Task<PagedResult<ProjectPersonDto>> ListAsync(int projectId, ProjectPeoplePagedRequest page, CancellationToken ct);

    Task<PagedResult<ProjectAccessChangeDto>> ListChangesAsync(int projectId, ProjectAccess access, ProjectPeoplePagedRequest page, CancellationToken ct);

    /// <summary>Whom the project can be shared with. Refused to whoever does not decide about access to it in every environment.</summary>
    Task<PagedResult<ProjectAccessCandidateDto>> ListCandidatesAsync(ListProjectAccessCandidatesRequest request, CancellationToken ct);
}

public sealed class ProjectPeopleService(IProjectPeopleDataProvider data, IProjectDataProvider projects, IProjectAccessService projectAccess, IRoleGivingGuard roleGiving) : IProjectPeopleService
{
    public async Task<PagedResult<ProjectPersonDto>> ListAsync(int projectId, ProjectPeoplePagedRequest page, CancellationToken ct)
    {
        var (project, access) = await LoadAsync(projectId, ct).ConfigureAwait(false);
        var (people, totalCount) = await data.GetPageAsync(project, access, page, ct).ConfigureAwait(false);
        var reasons = await data.GetReasonsAsync(project, access, IdsOf(people), ct).ConfigureAwait(false);

        foreach (var person in people) (person.Roles, person.AsMember) = reasons[person.UserId];

        return new PagedResult<ProjectPersonDto> { Items = people, TotalCount = totalCount };
    }

    public async Task<PagedResult<ProjectAccessChangeDto>> ListChangesAsync(int projectId, ProjectAccess access, ProjectPeoplePagedRequest page, CancellationToken ct)
    {
        var (project, now) = await LoadAsync(projectId, ct).ConfigureAwait(false);
        var (people, totalCount) = await data.GetChangedPageAsync(project, now, access, page, ct).ConfigureAwait(false);
        var ids = IdsOf(people);

        var before = await data.GetReasonsAsync(project, now, ids, ct).ConfigureAwait(false);
        var after = await data.GetReasonsAsync(project, access, ids, ct).ConfigureAwait(false);

        var changes = people.Select(person => ChangeOf(person, before[person.UserId], after[person.UserId])).ToList();

        return new PagedResult<ProjectAccessChangeDto> { Items = changes, TotalCount = totalCount };
    }

    public async Task<PagedResult<ProjectAccessCandidateDto>> ListCandidatesAsync(ListProjectAccessCandidatesRequest request, CancellationToken ct)
    {
        var project = await LoadProjectAsync(request.ProjectId, ct).ConfigureAwait(false);

        await roleGiving.EnsureMayChangeAccessAsync(project.Id, project.SpaceId, ProjectAccess.FollowsSpace, ct).ConfigureAwait(false);

        var (candidates, totalCount) = await data.GetCandidatesPageAsync(project.SpaceId, request.Keyword, request.Skip, request.Take, ct).ConfigureAwait(false);

        return new PagedResult<ProjectAccessCandidateDto> { Items = candidates, TotalCount = totalCount };
    }

    private static ProjectAccessChangeDto ChangeOf(ProjectPersonDto person, ProjectAccessReasons before, ProjectAccessReasons after) => new()
    {
        UserId = person.UserId,
        Name = person.Name,
        IsService = person.IsService,
        SeesItNow = before.Sees,
        WouldSeeIt = after.Sees,
        LostRoles = OnlyIn(before.Roles, after.Roles),
        GainedRoles = OnlyIn(after.Roles, before.Roles),
        LostAsMember = before.AsMember.Except(after.AsMember).ToList(),
        GainedAsMember = after.AsMember.Except(before.AsMember).ToList()
    };

    private static List<ProjectAccessSourceDto> OnlyIn(IEnumerable<ProjectAccessSourceDto> roles, IEnumerable<ProjectAccessSourceDto> others) => roles.ExceptBy(others.Select(role => role.Id), role => role.Id).ToList();

    private static List<int> IdsOf(List<ProjectPersonDto> people) => people.Select(person => person.UserId).ToList();

    private async Task<(Project Project, ProjectAccess Access)> LoadAsync(int projectId, CancellationToken ct)
    {
        var project = await LoadProjectAsync(projectId, ct).ConfigureAwait(false);

        return (project, (await projectAccess.GetAsync(projectId, ct).ConfigureAwait(false)).Access);
    }

    private async Task<Project> LoadProjectAsync(int projectId, CancellationToken ct) => await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Project", projectId);
}
