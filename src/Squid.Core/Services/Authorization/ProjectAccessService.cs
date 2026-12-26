using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Events;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Authorization;

/// <summary>Who a project is open to: read, and changed as one step with its line in the project's history.</summary>
public interface IProjectAccessService : IScopedDependency
{
    Task<ProjectAccessDto> GetAsync(int projectId, CancellationToken ct);

    Task<ProjectAccessDto> SetAsync(int projectId, ProjectAccess access, CancellationToken ct);
}

public sealed class ProjectAccessService(IRepository repository, IUnitOfWork unitOfWork, IProjectDataProvider projects, IProjectAccessWriter writer, IRoleGivingGuard roleGiving, IRoleGivingTransaction roleGivingTransaction, IEventService events) : IProjectAccessService
{
    public async Task<ProjectAccessDto> GetAsync(int projectId, CancellationToken ct)
    {
        await LoadProjectAsync(projectId, ct).ConfigureAwait(false);

        var access = await repository.QueryNoTracking<ProjectAccessSetting>(a => a.ProjectId == projectId).Select(a => a.Access).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new ProjectAccessDto { ProjectId = projectId, Access = access };
    }

    public Task<ProjectAccessDto> SetAsync(int projectId, ProjectAccess access, CancellationToken ct) => roleGivingTransaction.RunAsync(() => ChangeAsync(projectId, access, ct), ct);

    private async Task<ProjectAccessDto> ChangeAsync(int projectId, ProjectAccess access, CancellationToken ct)
    {
        var project = await LoadProjectAsync(projectId, ct).ConfigureAwait(false);

        await roleGiving.EnsureMayChangeAccessAsync(projectId, project.SpaceId, access, ct).ConfigureAwait(false);

        var before = await writer.SetAsync(projectId, access, ct).ConfigureAwait(false) ?? throw NotFound(projectId);

        if (before != access) await RecordAsync(project, before, access, ct).ConfigureAwait(false);

        return new ProjectAccessDto { ProjectId = projectId, Access = access };
    }

    // An ordinary change of the project, which every server version and page can show.
    private async Task RecordAsync(Project project, ProjectAccess before, ProjectAccess after, CancellationToken ct)
    {
        await events.RecordAsync(new RecordEventRequest
        {
            Category = EventCategory.DocumentModified,
            SpaceId = project.SpaceId,
            ProjectId = project.Id,
            DocumentId = project.Id,
            References = new DocumentEventReferences
            {
                DocumentType = nameof(Project),
                Name = project.Name,
                DocumentId = project.Id,
                Changes = [new DocumentFieldChange { Field = nameof(ProjectAccessSetting.Access), OldValue = before.ToString(), NewValue = after.ToString() }]
            }
        }, ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<Project> LoadProjectAsync(int projectId, CancellationToken ct) => await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false) ?? throw NotFound(projectId);

    private static DeploymentEntityNotFoundException NotFound(int projectId) => new("Project", projectId);
}
