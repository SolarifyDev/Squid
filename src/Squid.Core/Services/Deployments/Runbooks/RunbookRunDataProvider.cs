using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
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

    Task<RunbookRun> FindByIdempotencyKeyAsync(int runbookId, int userId, Guid key, CancellationToken ct);

    Task<GetRunbookRunsResponseData> GetHistoryAsync(
        Runbook runbook, HashSet<int> allowedEnvironmentIds, int pageIndex, int pageSize, CancellationToken ct);

    Task<bool> FailExecutionAsync(int serverTaskId, string owner, string message, CancellationToken cancellationToken = default);

    Task RecoverUndispatchedAsync(DateTimeOffset dispatchCutoff,
        CancellationToken cancellationToken = default);

    Task RecoverUndispatchedAsync(TimeSpan dispatchGracePeriod,
        CancellationToken cancellationToken = default);

    Task PruneSettledCheckpointsAsync(DateTimeOffset settledBefore, int batchSize, CancellationToken ct);
}

public sealed class RunbookRunDataProvider(
    IRepository repository,
    IGenericDataProvider transactions,
    IRunbookHistoryDataProvider history) : IRunbookRunDataProvider
{
    public async Task<RunbookRun> CreateAsync(RunbookRun run, CancellationToken cancellationToken = default)
    {
        var task = run.Task;
        try
        {
            return await transactions.ExecuteInTransactionAsync(async ct =>
            {
                // Enforce global lock order: environment (FOR SHARE) -> runbook (FOR SHARE).
                // Locking the environment serializes run creation with EnvironmentService.DeleteEnvironmentsAsync
                // even when the Runbook is unrestricted (AllowedEnvironmentIds = []).
                var environmentExists = await history.LockEnvironmentAsync(run.EnvironmentId, run.SpaceId, ct).ConfigureAwait(false);

                if (!await history.LockRunbookForRunAsync(run.RunbookId, ct).ConfigureAwait(false))
                    throw new RunbookEntityNotFoundException("Runbook", run.RunbookId);

                var current = await repository.QueryNoTracking<Runbook>(item => item.Id == run.RunbookId)
                    .Select(item => new { item.ProjectId, item.SpaceId, item.PublishedSnapshotId, item.AllowedEnvironmentIds })
                    .SingleAsync(ct).ConfigureAwait(false);
                if (current.ProjectId != run.ProjectId || current.SpaceId != run.SpaceId || current.PublishedSnapshotId != run.SnapshotId)
                    throw new RunbookConflictException("runbook.snapshot_changed",
                        "The published version changed before the run was accepted.");
                if (!environmentExists)
                    throw new RunbookEntityNotFoundException("Environment", run.EnvironmentId);
                if (current.AllowedEnvironmentIds.Length > 0 && !current.AllowedEnvironmentIds.Contains(run.EnvironmentId))
                    throw new RunbookValidationException("runbook.environment_not_allowed", nameof(RunbookRun.EnvironmentId),
                        "This environment is not allowed by the Runbook settings.");

                // EF inserts the new task first and propagates its key to the run.
                await repository.InsertAsync(run, ct).ConfigureAwait(false);
                return run;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (RunbookDbExceptionMapper.IsIdempotencyConflict(ex))
        {
            // The transaction rolled back. EF still tracks the attempted graph, so
            // detach just those rows before the mediator's final SaveChanges.
            repository.Detach(run);
            repository.Detach(task);
            throw;
        }
    }

    public Task<RunbookRun> GetByIdAsync(int runId, CancellationToken cancellationToken = default) =>
        repository.QueryNoTracking<RunbookRun>(run => run.Id == runId)
            .Include(run => run.Task)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<RunbookRun> GetByServerTaskIdAsync(int serverTaskId, CancellationToken cancellationToken = default) =>
        repository.QueryNoTracking<RunbookRun>(run => run.ServerTaskId == serverTaskId)
            .Include(run => run.Task)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<RunbookRun> FindByIdempotencyKeyAsync(int runbookId, int userId, Guid key, CancellationToken ct)
    {
        // Read the receipt first: a run committed between the two reads must not
        // be mistaken for pruned history. Insert still fences any missed race.
        var accepted = await history.HasRunRequestAsync(runbookId, userId, key, ct).ConfigureAwait(false);
        var existing = await repository.QueryNoTracking<RunbookRun>(run =>
                run.RunbookId == runbookId && run.InitiatedBy == userId && run.IdempotencyKey == key)
            .Include(run => run.Task)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (existing == null && accepted)
            throw new RunbookConflictException("runbook.run_history_pruned",
                "This request was already accepted, but its Runbook run history was removed.");

        return existing;
    }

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

    public async Task<bool> FailExecutionAsync(int serverTaskId, string owner, string message, CancellationToken cancellationToken = default) =>
        await MarkFailedAsync(task => task.Id == serverTaskId && task.ServerTaskType == RunbookTaskTypes.Runbook
                                                       && task.State == TaskState.Executing && task.LeaseOwner == owner,
            message, cancellationToken).ConfigureAwait(false) == 1;

    public async Task RecoverUndispatchedAsync(DateTimeOffset dispatchCutoff,
        CancellationToken cancellationToken = default)
    {
        // Running tasks (including unleased legacy Runbooks) go through the
        // lease reaper, which verifies outstanding script tickets before close.
        await MarkFailedAsync(task => task.ServerTaskType == RunbookTaskTypes.Runbook
                                      && task.State == TaskState.Pending
                                      && (task.JobId == null || task.JobId == "")
                                      && task.QueueTime < dispatchCutoff,
            "Runbook dispatch was not confirmed. The task was closed and will not be replayed.",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RecoverUndispatchedAsync(TimeSpan dispatchGracePeriod,
        CancellationToken cancellationToken = default)
    {
        // DateTimeOffset.UtcNow inside the query translates to the database clock now(), avoiding cross-pod clock skew.
        await MarkFailedAsync(task => task.ServerTaskType == RunbookTaskTypes.Runbook
                                      && task.State == TaskState.Pending
                                      && (task.JobId == null || task.JobId == "")
                                      && task.QueueTime < DateTimeOffset.UtcNow - dispatchGracePeriod,
            "Runbook dispatch was not confirmed. The task was closed and will not be replayed.",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task PruneSettledCheckpointsAsync(DateTimeOffset settledBefore, int batchSize, CancellationToken ct)
    {
        // Terminal task states cannot resume. Still require an empty ledger:
        // administrative force-cancel can leave remote stop evidence unknown.
        // Give the normal completion path time to close logs and activities.
        var settled = repository.QueryNoTracking<RunbookRun>(run =>
                run.Task.ServerTaskType == RunbookTaskTypes.Runbook && run.Task.LeaseOwner == null
                && run.Task.SpaceId == run.SpaceId && run.Task.ProjectId == run.ProjectId
                && run.Task.EnvironmentId == run.EnvironmentId
                && RunbookHistoryDataProvider.TerminalStates.Contains(run.Task.State)
                && run.Task.CompletedTime < settledBefore)
            .Select(run => run.ServerTaskId);
        var checkpointIds = repository.QueryNoTracking<DeploymentExecutionCheckpoint>(checkpoint =>
                checkpoint.DeploymentId == null
                && (checkpoint.InFlightScriptsJson == "[]" || checkpoint.InFlightScriptsJson == "{}")
                && settled.Contains(checkpoint.ServerTaskId))
            .OrderBy(checkpoint => checkpoint.Id).Select(checkpoint => checkpoint.Id).Take(batchSize);

        // Recheck the ledger on the row being deleted, including after waiting
        // for a concurrent update, rather than deleting previously read IDs.
        await repository.ExecuteDeleteAsync<DeploymentExecutionCheckpoint>(checkpoint =>
            checkpointIds.Contains(checkpoint.Id)
            && (checkpoint.InFlightScriptsJson == "[]" || checkpoint.InFlightScriptsJson == "{}"), ct).ConfigureAwait(false);
    }

    private Task<int> MarkFailedAsync(Expression<Func<ServerTaskEntity, bool>> predicate, string message, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var dataVersion = Guid.NewGuid().ToByteArray();
        return repository.ExecuteUpdateAsync(predicate,
            setters => setters
                .SetProperty(task => task.State, TaskState.Failed)
                .SetProperty(task => task.ErrorMessage, message)
                .SetProperty(task => task.HasWarningsOrErrors, true)
                .SetProperty(task => task.CompletedTime, now)
                .SetProperty(task => task.DurationSeconds,
                    task => task.StartTime.HasValue
                        ? (now > task.StartTime.Value ? (int)(now - task.StartTime.Value).TotalSeconds : 0)
                        : task.DurationSeconds)
                .SetProperty(task => task.BusinessProcessState, TaskState.Failed)
                .SetProperty(task => task.LeaseOwner, (string)null)
                .SetProperty(task => task.LeaseRenewedAt, (DateTimeOffset?)null)
                .SetProperty(task => task.LastModifiedDate, now)
                .SetProperty(task => task.DataVersion, dataVersion), ct);
    }
}
