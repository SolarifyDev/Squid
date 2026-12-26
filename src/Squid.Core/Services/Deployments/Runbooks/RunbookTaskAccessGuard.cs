using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookTaskAccessGuard : IScopedDependency
{
    Task EnsureCanViewAsync(ServerTaskEntity task, CancellationToken cancellationToken = default);

    Task<RunbookRun> GetReadableRunAsync(int runId, CancellationToken cancellationToken = default);
    Task<RunbookRun> GetCancellableRunAsync(int runId, CancellationToken cancellationToken = default);
}

public sealed class RunbookTaskAccessGuard(
    IRunbookRunDataProvider runbookRunDataProvider,
    IRunbookDataProvider runbookDataProvider,
    IProjectDataProvider projectDataProvider,
    IAuthorizationService authorizationService,
    ICurrentUser currentUser) : IRunbookTaskAccessGuard
{
    public async Task EnsureCanViewAsync(ServerTaskEntity task, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(task?.ServerTaskType, RunbookTaskTypes.Runbook, StringComparison.OrdinalIgnoreCase))
            return;

        var run = await runbookRunDataProvider
            .GetByServerTaskIdAsync(task.Id, cancellationToken)
            .ConfigureAwait(false);

        await EnsureRunAccessAsync(run, task, "Task", task.Id, Permission.RunbookView, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RunbookRun> GetReadableRunAsync(int runId, CancellationToken cancellationToken = default)
    {
        var run = await runbookRunDataProvider.GetByIdAsync(runId, cancellationToken).ConfigureAwait(false);
        await EnsureRunAccessAsync(run, run?.Task, "Runbook Run", runId, Permission.RunbookView, cancellationToken).ConfigureAwait(false);
        return run;
    }

    public async Task<RunbookRun> GetCancellableRunAsync(int runId, CancellationToken cancellationToken = default)
    {
        var run = await runbookRunDataProvider.GetByIdAsync(runId, cancellationToken).ConfigureAwait(false);
        await EnsureRunAccessAsync(run, run?.Task, "Runbook Run", runId, Permission.RunbookRun, cancellationToken).ConfigureAwait(false);
        return run;
    }

    private async Task EnsureRunAccessAsync(RunbookRun run, ServerTaskEntity task,
        string entity, int id, Permission permission, CancellationToken cancellationToken)
    {
        if (run == null || task == null || run.ServerTaskId != task.Id
            || !string.Equals(task.ServerTaskType, RunbookTaskTypes.Runbook, StringComparison.OrdinalIgnoreCase)
            || task.ProjectId != run.ProjectId || task.SpaceId != run.SpaceId
            || task.EnvironmentId != run.EnvironmentId)
        {
            throw new RunbookEntityNotFoundException(entity, id);
        }

        var runbook = await runbookDataProvider
            .GetRunbookByIdAndProjectAsync(run.RunbookId, run.ProjectId, cancellationToken)
            .ConfigureAwait(false);

        if (runbook == null || runbook.ProjectId != run.ProjectId || runbook.SpaceId != run.SpaceId)
            throw new RunbookEntityNotFoundException(entity, id);

        var project = await projectDataProvider.GetProjectByIdAsync(run.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project == null)
        {
            // Keep surviving task records manageable after their project is deleted.
            if (currentUser.IsInternal) return;
            if (currentUser.Id is int userId &&
                (await authorizationService.CheckPermissionAsync(new PermissionCheckRequest
                {
                    UserId = userId,
                    Permission = Permission.AdministerSystem
                }, cancellationToken).ConfigureAwait(false)).IsAuthorized)
                return;

            throw new RunbookEntityNotFoundException(entity, id);
        }

        if (project.SpaceId != run.SpaceId)
            throw new RunbookEntityNotFoundException(entity, id);

        if (currentUser.IsInternal)
            return;
        if (currentUser.Id == null)
            throw new PermissionDeniedException(permission, "Authorization rejected: user identity not resolved.");

        await authorizationService.EnsurePermissionAsync(new PermissionCheckRequest
        {
            UserId = currentUser.Id.Value,
            Permission = permission,
            ProjectId = run.ProjectId,
            SpaceId = run.SpaceId,
            EnvironmentId = run.EnvironmentId,
            ProjectGroupId = project.ProjectGroupId
        }, cancellationToken).ConfigureAwait(false);
    }
}
