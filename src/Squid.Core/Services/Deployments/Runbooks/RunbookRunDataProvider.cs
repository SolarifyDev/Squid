using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public static class RunbookTaskTypes
{
    public const string Runbook = "Runbook";
}

public interface IRunbookRunDataProvider : IScopedDependency
{
    Task<RunbookRun> CreateAsync(
        RunbookRun run,
        CancellationToken cancellationToken = default);

    Task<RunbookRun> GetByIdAsync(
        int runId,
        CancellationToken cancellationToken = default);

    Task<RunbookRun> GetByServerTaskIdAsync(
        int serverTaskId,
        CancellationToken cancellationToken = default);

    Task<GetRunbookRunsResponseData> GetHistoryAsync(
        Runbook runbook, HashSet<int> allowedEnvironmentIds, int pageIndex, int pageSize, CancellationToken ct);

    /// <summary>
    /// Claims a queued Runbook task exactly once. A zero-row update means another
    /// delivery already claimed or completed the task, so the caller must not run
    /// the script a second time.
    /// </summary>
    Task<bool> TryClaimAsync(
        int serverTaskId,
        CancellationToken cancellationToken = default);

    Task<bool> RefreshExecutionHeartbeatAsync(int serverTaskId, CancellationToken cancellationToken = default);

    Task FailExecutionAsync(int serverTaskId, string message, CancellationToken cancellationToken = default);

    Task RecoverInterruptedAsync(DateTimeOffset dispatchCutoff, DateTimeOffset heartbeatCutoff,
        CancellationToken cancellationToken = default);
}

public sealed class RunbookRunDataProvider(
    IRepository repository,
    IGenericDataProvider transactions) : IRunbookRunDataProvider
{
    public Task<RunbookRun> CreateAsync(RunbookRun run, CancellationToken cancellationToken = default) =>
        transactions.ExecuteInTransactionAsync(async ct =>
        {
            // EF inserts the new task first and propagates its key to the run.
            await repository.InsertAsync(run, ct).ConfigureAwait(false);
            return run;
        }, cancellationToken);

    public Task<RunbookRun> GetByIdAsync(int runId, CancellationToken cancellationToken = default) =>
        repository.QueryNoTracking<RunbookRun>(run => run.Id == runId)
            .Include(run => run.Task)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<RunbookRun> GetByServerTaskIdAsync(int serverTaskId, CancellationToken cancellationToken = default) =>
        repository.QueryNoTracking<RunbookRun>(run => run.ServerTaskId == serverTaskId)
            .Include(run => run.Task)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<GetRunbookRunsResponseData> GetHistoryAsync(
        Runbook runbook, HashSet<int> allowedEnvironmentIds, int pageIndex, int pageSize, CancellationToken ct)
    {
        var query = HistoryQuery(runbook);
        if (allowedEnvironmentIds != null)
            query = query.Where(run => allowedEnvironmentIds.Contains(run.EnvironmentId));

        var count = await query.CountAsync(ct).ConfigureAwait(false);
        var offset = (long)(pageIndex - 1) * pageSize;
        if (offset >= count)
            return new GetRunbookRunsResponseData { Count = count };

        var runs = from run in query.OrderByDescending(run => run.CreatedDate).ThenByDescending(run => run.Id)
                       .Skip((int)offset).Take(pageSize)
                   join snapshot in repository.QueryNoTracking<RunbookSnapshot>() on run.SnapshotId equals snapshot.Id
                   join environment in repository.QueryNoTracking<EnvironmentEntity>(env => env.SpaceId == runbook.SpaceId)
                       on run.EnvironmentId equals environment.Id into environments
                   from environment in environments.DefaultIfEmpty()
                   orderby run.CreatedDate descending, run.Id descending
                   select new RunbookRunStatusDto
                   {
                       Id = run.Id,
                       RunbookId = run.RunbookId,
                       SnapshotId = run.SnapshotId,
                       SnapshotVersion = snapshot.Version,
                       TaskId = run.ServerTaskId,
                       ProjectId = run.ProjectId,
                       SpaceId = run.SpaceId,
                       EnvironmentId = run.EnvironmentId,
                       EnvironmentName = environment.Name,
                       InitiatedBy = run.InitiatedBy,
                       CreatedDate = run.CreatedDate,
                       State = run.Task.State,
                       StartTime = run.Task.StartTime,
                       CompletedTime = run.Task.CompletedTime,
                       ErrorMessage = run.Task.ErrorMessage
                   };

        return new GetRunbookRunsResponseData { Count = count, Runs = await runs.ToListAsync(ct).ConfigureAwait(false) };
    }

    private IQueryable<RunbookRun> HistoryQuery(Runbook runbook) =>
        repository.QueryNoTracking<RunbookRun>(run =>
            run.RunbookId == runbook.Id && run.ProjectId == runbook.ProjectId && run.SpaceId == runbook.SpaceId
            && run.Task.ServerTaskType == RunbookTaskTypes.Runbook
            && run.Task.ProjectId == run.ProjectId && run.Task.SpaceId == run.SpaceId
            && run.Task.EnvironmentId == run.EnvironmentId);

    public async Task<bool> TryClaimAsync(int serverTaskId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var dataVersion = Guid.NewGuid().ToByteArray();
        var rows = await repository.ExecuteUpdateAsync<ServerTaskEntity>(
            task => task.Id == serverTaskId
                    && task.ServerTaskType == RunbookTaskTypes.Runbook
                    && task.State == TaskState.Pending,
            setters => setters
                .SetProperty(task => task.State, TaskState.Executing)
                .SetProperty(task => task.StartTime, now)
                .SetProperty(task => task.LastModifiedDate, now)
                .SetProperty(task => task.DataVersion, dataVersion),
            cancellationToken).ConfigureAwait(false);

        return rows == 1;
    }

    public async Task<bool> RefreshExecutionHeartbeatAsync(int serverTaskId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await repository.ExecuteUpdateAsync<ServerTaskEntity>(
            task => task.Id == serverTaskId && task.ServerTaskType == RunbookTaskTypes.Runbook
                                            && task.State == TaskState.Executing,
            setters => setters.SetProperty(task => task.LastModifiedDate, now), cancellationToken).ConfigureAwait(false);

        return rows == 1;
    }

    public Task FailExecutionAsync(int serverTaskId, string message, CancellationToken cancellationToken = default) =>
        MarkFailedAsync(task => task.Id == serverTaskId && task.ServerTaskType == RunbookTaskTypes.Runbook
                                                       && task.State == TaskState.Executing, message, cancellationToken);

    public async Task RecoverInterruptedAsync(DateTimeOffset dispatchCutoff, DateTimeOffset heartbeatCutoff,
        CancellationToken cancellationToken = default)
    {
        // Check both conditions in the UPDATE so a concurrently recorded job ID,
        // claim, heartbeat, or completion wins if it was committed first.
        await MarkFailedAsync(task => task.ServerTaskType == RunbookTaskTypes.Runbook
                                      && task.State == TaskState.Pending
                                      && (task.JobId == null || task.JobId == "")
                                      && task.QueueTime < dispatchCutoff,
            "Runbook dispatch was not confirmed. The task was closed and will not be replayed.",
            cancellationToken).ConfigureAwait(false);

        await MarkFailedAsync(task => task.ServerTaskType == RunbookTaskTypes.Runbook
                                      && task.State == TaskState.Executing
                                      && task.LastModifiedDate < heartbeatCutoff,
            "Runbook worker stopped reporting. The script outcome is unknown and the task will not be replayed.",
            cancellationToken).ConfigureAwait(false);
    }

    private Task MarkFailedAsync(Expression<Func<ServerTaskEntity, bool>> predicate, string message, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var dataVersion = Guid.NewGuid().ToByteArray();
        return repository.ExecuteUpdateAsync(predicate,
            setters => setters
                .SetProperty(task => task.State, TaskState.Failed)
                .SetProperty(task => task.ErrorMessage, message)
                .SetProperty(task => task.HasWarningsOrErrors, true)
                .SetProperty(task => task.CompletedTime, now)
                .SetProperty(task => task.LastModifiedDate, now)
                .SetProperty(task => task.DataVersion, dataVersion), ct);
    }
}
