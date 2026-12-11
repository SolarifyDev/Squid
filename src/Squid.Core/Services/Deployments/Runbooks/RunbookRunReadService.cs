using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookRunReadService : IScopedDependency
{
    Task<RunbookRunStatusDto> GetStatusAsync(int runId, CancellationToken ct = default, int? spaceId = null);

    Task<ServerTaskLogPageDto> GetLogsAsync(int runId, long? afterSequenceNumber, int? take, CancellationToken ct = default, int? spaceId = null);
}

public sealed class RunbookRunReadService(
    IRunbookTaskAccessGuard accessGuard,
    IRunbookPublicationDataProvider publications,
    IEnvironmentDataProvider environments,
    IServerTaskLogDataProvider logDataProvider,
    IDeploymentLogWriter logWriter = null) : IRunbookRunReadService
{
    private const int DefaultLogTake = 200;
    private const int MaxLogTake = 1000;

    public async Task<RunbookRunStatusDto> GetStatusAsync(int runId, CancellationToken ct = default, int? spaceId = null)
    {
        var run = await GetReadableRunAsync(runId, spaceId, ct).ConfigureAwait(false);
        var snapshot = await publications.GetPublishedAsync(run.RunbookId, run.SnapshotId, ct).ConfigureAwait(false)
            ?? throw new RunbookEntityNotFoundException("Runbook Run", runId);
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
        var run = await accessGuard.GetReadableRunAsync(runId, ct).ConfigureAwait(false);
        if (spaceId.HasValue && run.SpaceId != spaceId.Value)
            throw new RunbookEntityNotFoundException("Runbook Run", runId);

        return run;
    }
}
