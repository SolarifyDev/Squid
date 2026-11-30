using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.ServerTask;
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
