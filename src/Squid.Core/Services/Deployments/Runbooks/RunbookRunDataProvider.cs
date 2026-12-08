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

    Task<RunbookRun> FindByIdempotencyKeyAsync(int runbookId, int userId, Guid key, CancellationToken ct);

    Task<GetRunbookRunsResponseData> GetHistoryAsync(
        Runbook runbook, HashSet<int> allowedEnvironmentIds, int pageIndex, int pageSize, CancellationToken ct);

    Task<bool> FailExecutionAsync(int serverTaskId, string owner, string message, CancellationToken cancellationToken = default);

    Task RecoverUndispatchedAsync(DateTimeOffset dispatchCutoff,
        CancellationToken cancellationToken = default);
}

public sealed class RunbookRunDataProvider(
    IRepository repository,
    IGenericDataProvider transactions,
    RunbookHistoryDataProvider history) : IRunbookRunDataProvider
{
    public async Task<RunbookRun> CreateAsync(RunbookRun run, CancellationToken cancellationToken = default)
    {
        var task = run.Task;
        try
        {
            return await transactions.ExecuteInTransactionAsync(async ct =>
            {
                if (!await history.LockRunbookForRunAsync(run.RunbookId, ct).ConfigureAwait(false))
                    throw new RunbookEntityNotFoundException("Runbook", run.RunbookId);
                var current = await repository.QueryNoTracking<Runbook>(item => item.Id == run.RunbookId)
                    .Select(item => new { item.ProjectId, item.SpaceId, item.PublishedSnapshotId })
                    .SingleAsync(ct).ConfigureAwait(false);
                if (current.ProjectId != run.ProjectId || current.SpaceId != run.SpaceId || current.PublishedSnapshotId != run.SnapshotId)
                    throw new RunbookConflictException("runbook.snapshot_changed",
                        "The published version changed before the run was accepted.");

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

    public Task<RunbookRun> FindByIdempotencyKeyAsync(int runbookId, int userId, Guid key, CancellationToken ct) =>
        repository.QueryNoTracking<RunbookRun>(run =>
                run.RunbookId == runbookId && run.InitiatedBy == userId && run.IdempotencyKey == key)
            .Include(run => run.Task)
            .SingleOrDefaultAsync(ct);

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
            && run.Task.EnvironmentId == run.EnvironmentId
            && run.Task.State != TaskState.Pending && run.Task.State != TaskState.Executing
            && run.Task.State != TaskState.Cancelling && run.Task.State != TaskState.Paused);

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
                .SetProperty(task => task.BusinessProcessState, TaskState.Failed)
                .SetProperty(task => task.LeaseOwner, (string)null)
                .SetProperty(task => task.LeaseRenewedAt, (DateTimeOffset?)null)
                .SetProperty(task => task.LastModifiedDate, now)
                .SetProperty(task => task.DataVersion, dataVersion), ct);
    }
}
