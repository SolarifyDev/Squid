using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookRunReadService : IScopedDependency
{
    Task<RunbookRunStatusDto> GetStatusAsync(int runId, CancellationToken ct = default);

    Task<ServerTaskLogPageDto> GetLogsAsync(int runId, long? afterSequenceNumber, int? take, CancellationToken ct = default);
}

public sealed class RunbookRunReadService(
    IRunbookTaskAccessGuard accessGuard,
    IRunbookPublicationDataProvider publications,
    IEnvironmentDataProvider environments,
    IServerTaskService tasks) : IRunbookRunReadService
{
    public async Task<RunbookRunStatusDto> GetStatusAsync(int runId, CancellationToken ct = default)
    {
        var run = await accessGuard.GetReadableRunAsync(runId, ct).ConfigureAwait(false);
        var snapshot = await publications.GetPublishedAsync(run.RunbookId, run.SnapshotId, ct).ConfigureAwait(false)
            ?? throw new DeploymentEntityNotFoundException("Runbook Run", runId);
        var environment = await environments.GetEnvironmentByIdAsync(run.EnvironmentId, ct).ConfigureAwait(false);

        return new RunbookRunStatusDto
        {
            Id = run.Id,
            RunbookId = run.RunbookId,
            SnapshotId = run.SnapshotId,
            SnapshotVersion = snapshot.Version,
            TaskId = run.ServerTaskId,
            ProjectId = run.ProjectId,
            SpaceId = run.SpaceId,
            EnvironmentId = run.EnvironmentId,
            EnvironmentName = environment?.SpaceId == run.SpaceId ? environment.Name : null,
            InitiatedBy = run.InitiatedBy,
            CreatedDate = run.CreatedDate,
            State = run.Task.State,
            StartTime = run.Task.StartTime,
            CompletedTime = run.Task.CompletedTime,
            ErrorMessage = run.Task.ErrorMessage
        };
    }

    public async Task<ServerTaskLogPageDto> GetLogsAsync(int runId, long? afterSequenceNumber, int? take, CancellationToken ct = default)
    {
        var run = await accessGuard.GetReadableRunAsync(runId, ct).ConfigureAwait(false);
        return await tasks.GetTaskLogsAsync(run.ServerTaskId, afterSequenceNumber, take, ct).ConfigureAwait(false);
    }
}
