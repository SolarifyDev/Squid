using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.ServerTask;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookRunReadService : IScopedDependency
{
    Task<RunbookRunStatusDto> GetStatusAsync(int runId, CancellationToken ct = default, int? spaceId = null);

    Task<ServerTaskLogPageDto> GetLogsAsync(int runId, long? afterSequenceNumber, int? take, CancellationToken ct = default, int? spaceId = null);
}

public sealed class RunbookRunReadService(
    IRepository repository,
    IAuthorizationService authorizationService,
    ICurrentUser currentUser,
    IRunbookTaskAccessGuard accessGuard,
    IServerTaskLogDataProvider logDataProvider,
    IDeploymentLogWriter logWriter = null) : IRunbookRunReadService
{
    private const int DefaultLogTake = 200;
    private const int MaxLogTake = 1000;

    public async Task<RunbookRunStatusDto> GetStatusAsync(int runId, CancellationToken ct = default, int? spaceId = null)
    {
        var row = await (
                from run in repository.QueryNoTracking<RunbookRun>(r => r.Id == runId)
                join task in repository.QueryNoTracking<ServerTaskEntity>()
                    on run.ServerTaskId equals task.Id
                join runbook in repository.QueryNoTracking<Runbook>()
                    on run.RunbookId equals runbook.Id
                join project in repository.QueryNoTracking<ProjectEntity>()
                    on run.ProjectId equals project.Id into projects
                from project in projects.DefaultIfEmpty()
                join snapshot in repository.QueryNoTracking<RunbookSnapshot>()
                    on new { run.RunbookId, SnapshotId = run.SnapshotId }
                    equals new { snapshot.RunbookId, SnapshotId = snapshot.Id } into snapshots
                from snapshot in snapshots.DefaultIfEmpty()
                join environment in repository.QueryNoTracking<EnvironmentEntity>()
                    on new { Id = run.EnvironmentId, run.SpaceId }
                    equals new { environment.Id, environment.SpaceId } into environments
                from environment in environments.DefaultIfEmpty()
                where task.ProjectId == run.ProjectId
                      && task.SpaceId == run.SpaceId
                      && task.EnvironmentId == run.EnvironmentId
                      && runbook.ProjectId == run.ProjectId
                      && runbook.SpaceId == run.SpaceId
                select new
                {
                    run.Id,
                    run.RunbookId,
                    run.SnapshotId,
                    run.ServerTaskId,
                    run.ProjectId,
                    run.SpaceId,
                    run.EnvironmentId,
                    run.InitiatedBy,
                    run.CreatedDate,
                    TaskType = task.ServerTaskType,
                    TaskState = task.State,
                    task.StartTime,
                    task.CompletedTime,
                    task.ErrorMessage,
                    ProjectSpaceId = (int?)project.SpaceId,
                    ProjectGroupId = (int?)project.ProjectGroupId,
                    SnapshotVersion = (int?)snapshot.Version,
                    EnvironmentName = environment.Name
                })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row == null || !string.Equals(row.TaskType, RunbookTaskTypes.Runbook, StringComparison.OrdinalIgnoreCase))
            throw new RunbookEntityNotFoundException("Runbook Run", runId);

        if (spaceId.HasValue && row.SpaceId != spaceId.Value)
            throw new RunbookEntityNotFoundException("Runbook Run", runId);

        if (row.ProjectSpaceId == null)
        {
            // Keep surviving task records manageable after their project is deleted.
            if (!currentUser.IsInternal)
            {
                if (currentUser.Id is not int userId
                    || !(await authorizationService.CheckPermissionAsync(new PermissionCheckRequest
                    {
                        UserId = userId,
                        Permission = Permission.AdministerSystem
                    }, ct).ConfigureAwait(false)).IsAuthorized)
                {
                    throw new RunbookEntityNotFoundException("Runbook Run", runId);
                }
            }
        }
        else
        {
            if (row.ProjectSpaceId.Value != row.SpaceId)
                throw new RunbookEntityNotFoundException("Runbook Run", runId);

            if (!currentUser.IsInternal)
            {
                if (currentUser.Id == null)
                    throw new PermissionDeniedException(Permission.RunbookView, "Authorization rejected: user identity not resolved.");

                await authorizationService.EnsurePermissionAsync(new PermissionCheckRequest
                {
                    UserId = currentUser.Id.Value,
                    Permission = Permission.RunbookView,
                    ProjectId = row.ProjectId,
                    SpaceId = row.SpaceId,
                    EnvironmentId = row.EnvironmentId,
                    ProjectGroupId = row.ProjectGroupId
                }, ct).ConfigureAwait(false);
            }
        }

        if (row.SnapshotVersion == null)
            throw new RunbookEntityNotFoundException("Runbook Run", runId);

        return new RunbookRunStatusDto
        {
            Id = row.Id,
            RunbookId = row.RunbookId,
            SnapshotId = row.SnapshotId,
            SnapshotVersion = row.SnapshotVersion.Value,
            TaskId = row.ServerTaskId,
            ProjectId = row.ProjectId,
            SpaceId = row.SpaceId,
            EnvironmentId = row.EnvironmentId,
            EnvironmentName = row.EnvironmentName,
            InitiatedBy = row.InitiatedBy,
            CreatedDate = row.CreatedDate,
            State = row.TaskState,
            StartTime = row.StartTime,
            CompletedTime = row.CompletedTime,
            ErrorMessage = row.ErrorMessage
        };
    }

    public async Task<ServerTaskLogPageDto> GetLogsAsync(int runId, long? afterSequenceNumber, int? take, CancellationToken ct = default, int? spaceId = null)
    {
        var run = await GetReadableRunAsync(runId, spaceId, ct).ConfigureAwait(false);
        if (logWriter != null)
            await logWriter.FlushAsync(ct).ConfigureAwait(false);

        var pageSize = take is > 0 ? Math.Min(take.Value, MaxLogTake) : DefaultLogTake;
        var logs = await logDataProvider
            .GetLogsByTaskIdAfterSequenceAsync(run.ServerTaskId, afterSequenceNumber, pageSize + 1, ct)
            .ConfigureAwait(false);

        var hasMore = logs.Count > pageSize;
        var pageItems = hasMore ? logs.Take(pageSize).ToList() : logs;
        var lastSequence = pageItems.Count == 0 ? (long?)null : pageItems[^1].SequenceNumber;

        return new ServerTaskLogPageDto
        {
            Items = pageItems.Select(ServerTaskService.MapLog).ToList(),
            HasMore = hasMore,
            LastSequenceNumber = lastSequence,
            NextAfterSequenceNumber = lastSequence
        };
    }

    private async Task<Squid.Core.Persistence.Entities.Deployments.RunbookRun> GetReadableRunAsync(int runId, int? spaceId, CancellationToken ct)
    {
        if (spaceId.HasValue)
        {
            var runSpaceId = await repository.QueryNoTracking<RunbookRun>(r => r.Id == runId)
                .Select(r => (int?)r.SpaceId)
                .SingleOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (runSpaceId != spaceId.Value)
                throw new RunbookEntityNotFoundException("Runbook Run", runId);
        }

        var run = await accessGuard.GetReadableRunAsync(runId, ct).ConfigureAwait(false);
        if (spaceId.HasValue && run.SpaceId != spaceId.Value)
            throw new RunbookEntityNotFoundException("Runbook Run", runId);

        return run;
    }
}
