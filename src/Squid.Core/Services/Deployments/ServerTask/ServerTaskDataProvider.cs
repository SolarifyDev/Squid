using System.Data;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.ServerTask;

public interface IServerTaskDataProvider : IScopedDependency
{
    Task AddServerTaskAsync(Persistence.Entities.Deployments.ServerTask task, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.ServerTask> GetPendingTaskAsync(CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.ServerTask> GetAndLockPendingTaskAsync(CancellationToken cancellationToken = default);

    Task UpdateServerTaskStateAsync(int taskId, string state, bool forceSave = true, CancellationToken cancellationToken = default);

    Task TransitionStateAsync(int taskId, string expectedCurrentState, string newState, CancellationToken cancellationToken = default);

    /// <summary>
    /// A transition made by one pipeline RUN. Out of a running state (Executing/Cancelling) it applies only while <paramref name="leaseOwner"/> still holds the
    /// row's lease, and throws <see cref="ServerTaskLeaseNotHeldException"/> when another run does; into Executing it stamps <paramref name="leaseOwner"/> as the
    /// claimant. A null owner is the unconditional form used by every non-run caller (cancel, resume, API).
    /// </summary>
    Task TransitionStateAsync(int taskId, string expectedCurrentState, string newState, string leaseOwner, CancellationToken cancellationToken = default);

    Task<List<Persistence.Entities.Deployments.ServerTask>> GetAllServerTasksAsync(CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.ServerTask> GetServerTaskByIdAsync(int taskId, CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.ServerTask> GetServerTaskByIdNoTrackingAsync(int taskId, CancellationToken cancellationToken = default);

    Task SetHasPendingInterruptionsAsync(int taskId, bool hasPending, CancellationToken cancellationToken = default);

    Task SetJobIdAsync(int taskId, string jobId, CancellationToken cancellationToken = default);

    Task ReplaceJobIdAsync(int taskId, string expectedJobId, string jobId, CancellationToken ct);

    Task RunWithTriggerTaskLockAsync(int taskId, bool waitForOwner, Func<Task> run, CancellationToken ct);

    Task<bool> IsCancellationRequestedAsync(int taskId, CancellationToken ct);

    Task<bool> TryClaimUnleasedCancellationAsync(int taskId, string leaseOwner, CancellationToken ct);

    Task PauseForRedeliveryAsync(int taskId, string leaseOwner, CancellationToken ct);

    Task SetErrorMessageAsync(int taskId, string errorMessage, CancellationToken cancellationToken = default);

    Task<bool> FailPendingRunbookDispatchAsync(int taskId, string errorMessage, CancellationToken cancellationToken = default);

    Task<bool> HasActiveTaskWithTagAsync(string tag, int excludeId, CancellationToken cancellationToken = default);

    Task<bool> IsImportedAsync(int serverTaskId, CancellationToken cancellationToken = default);

    /// <summary>A cheap existence probe (no entity load) for "a user asked this running task to cancel" — the row is <c>Cancelling</c>.</summary>
    Task<bool> IsCancelRequestedAsync(int serverTaskId, CancellationToken cancellationToken = default);

    Task<(int TotalCount, List<Persistence.Entities.Deployments.ServerTask> Items)> GetServerTasksByProjectAsync(int projectId, string state, int skip, int take, CancellationToken cancellationToken = default);

    Task<PagedResult<Persistence.Entities.Deployments.ServerTask>> GetServerTaskPageAsync(ListServerTasksRequest request, CancellationToken cancellationToken = default);
}

public partial class ServerTaskDataProvider : IServerTaskDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    // A suspending parallel step pauses the task while its siblings use the same scoped DbContext, so state transitions go through the gate.
    private readonly IScopedDbGate _dbGate;
    private readonly IResourceScopeFilter _scopeFilter;
    private readonly ILiveSignal _live;

    public ServerTaskDataProvider(IRepository repository, IUnitOfWork unitOfWork, IResourceScopeFilter scopeFilter, IScopedDbGate dbGate = null, ILiveSignal live = null)
    {
        _live = live;
        _scopeFilter = scopeFilter;
        _repository = repository;
        _unitOfWork = unitOfWork;
        _dbGate = dbGate ?? new ScopedDbGate();
    }

    public async Task AddServerTaskAsync(Persistence.Entities.Deployments.ServerTask task, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        task.DataVersion ??= Guid.NewGuid().ToByteArray();

        await _repository.InsertAsync(task, cancellationToken).ConfigureAwait(false);

        if (forceSave)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<Persistence.Entities.Deployments.ServerTask> GetPendingTaskAsync(CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(t => t.State == TaskState.Pending)
            .OrderBy(t => t.QueueTime)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.ServerTask> GetAndLockPendingTaskAsync(CancellationToken cancellationToken = default)
    {
        using var transaction = await _repository.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);

        try
        {
            var task = await _repository.Query<Persistence.Entities.Deployments.ServerTask>(t => t.State == TaskState.Pending)
                .OrderBy(t => t.QueueTime)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (task != null)
            {
                TaskState.EnsureValidTransition(task.State, TaskState.Executing);

                task.State = TaskState.Executing;
                task.StartTime = DateTimeOffset.UtcNow;
                task.DataVersion = Guid.NewGuid().ToByteArray();
                await _repository.UpdateAsync(task, cancellationToken).ConfigureAwait(false);
                await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return task;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    public async Task UpdateServerTaskStateAsync(int taskId, string state, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        var task = await _repository.GetByIdAsync<Persistence.Entities.Deployments.ServerTask>(taskId, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (task != null)
        {
            task.State = state;
            task.DataVersion = Guid.NewGuid().ToByteArray();
            await _repository.UpdateAsync(task, cancellationToken).ConfigureAwait(false);

            if (forceSave)
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public Task TransitionStateAsync(int taskId, string expectedCurrentState, string newState, CancellationToken cancellationToken = default)
        => TransitionStateAsync(taskId, expectedCurrentState, newState, null, cancellationToken);

    public Task TransitionStateAsync(int taskId, string expectedCurrentState, string newState, string leaseOwner, CancellationToken cancellationToken = default)
        => _dbGate.RunAsync(() => TransitionStateGatedAsync(taskId, expectedCurrentState, newState, leaseOwner, cancellationToken), cancellationToken);

    public Task PauseForRedeliveryAsync(int taskId, string leaseOwner, CancellationToken ct)
        => _dbGate.RunAsync(() => TransitionStateGatedAsync(taskId, TaskState.Executing, TaskState.Paused, leaseOwner, ct, resumeOnRedelivery: true), ct);

    private async Task TransitionStateGatedAsync(int taskId, string expectedCurrentState, string newState, string leaseOwner, CancellationToken cancellationToken, bool resumeOnRedelivery = false)
    {
        TaskState.EnsureValidTransition(expectedCurrentState, newState);

        var now = DateTimeOffset.UtcNow;
        var dataVersion = Guid.NewGuid().ToByteArray();

        int rowsAffected;

        try
        {
            rowsAffected = await ExecuteStateUpdateAsync(ExpectedRow(taskId, expectedCurrentState, leaseOwner), newState, leaseOwner, now, dataVersion, resumeOnRedelivery, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsActiveSlotConflict(ex, newState))
        {
            throw new ConcurrencySlotOccupiedException(await ReadConcurrencyTagAsync(taskId, cancellationToken).ConfigureAwait(false));
        }

        if (rowsAffected == 0)
            await ThrowTransitionErrorAsync(taskId, expectedCurrentState, newState, leaseOwner, cancellationToken).ConfigureAwait(false);

        _live?.Changed(LiveTopic.ServerTask(taskId));
    }

    // A run leaves a running state only while it still holds the lease: another run's row is never this run's to pause, finish or cancel.
    private static Expression<Func<Persistence.Entities.Deployments.ServerTask, bool>> ExpectedRow(int taskId, string expectedCurrentState, string leaseOwner)
    {
        if (leaseOwner == null || !IsRunOwned(expectedCurrentState)) return t => t.Id == taskId && t.State == expectedCurrentState;

        return t => t.Id == taskId && t.State == expectedCurrentState && t.LeaseOwner == leaseOwner;
    }

    private static bool IsRunOwned(string state)
        => string.Equals(state, TaskState.Executing, StringComparison.OrdinalIgnoreCase) || string.Equals(state, TaskState.Cancelling, StringComparison.OrdinalIgnoreCase);

    // A second pod's →Executing transition for a ConcurrencyTag that already has an active task
    // violates the ux_server_task_active_per_tag unique partial index (Postgres 23505). Only
    // →Executing adds a row to the active set, so scope the mapping to that newState and to that
    // specific index (by name) — any other unique violation propagates unchanged.
    private static bool IsActiveSlotConflict(Exception ex, string newState)
        => string.Equals(newState, TaskState.Executing, StringComparison.OrdinalIgnoreCase)
           && FindPostgresException(ex) is { SqlState: "23505" } pg
           && string.Equals(pg.ConstraintName, Persistence.EntityConfigurations.ServerTaskConfiguration.OneActivePerTagIndexName, StringComparison.Ordinal);

    private static Npgsql.PostgresException FindPostgresException(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
            if (current is Npgsql.PostgresException pg) return pg;

        return null;
    }

    private async Task<string> ReadConcurrencyTagAsync(int taskId, CancellationToken ct)
    {
        var task = await _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(t => t.Id == taskId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return task?.ConcurrencyTag ?? string.Empty;
    }

    private Task<int> ExecuteStateUpdateAsync(Expression<Func<Persistence.Entities.Deployments.ServerTask, bool>> row, string newState, string leaseOwner, DateTimeOffset now, byte[] dataVersion, bool resumeOnRedelivery, CancellationToken ct)
    {
        if (TaskState.IsTerminal(newState)) return UpdateToTerminalAsync(row, newState, now, dataVersion, ct);

        if (string.Equals(newState, TaskState.Executing, StringComparison.OrdinalIgnoreCase)) return UpdateToExecutingAsync(row, newState, leaseOwner ?? ServerTaskLeaseOwner.Current, now, dataVersion, ct);

        if (string.Equals(newState, TaskState.Paused, StringComparison.OrdinalIgnoreCase)) return UpdateToPausedAsync(row, newState, now, dataVersion, resumeOnRedelivery, ct);

        return _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            row,
            s => s.SetProperty(t => t.State, newState)
                  .SetProperty(t => t.DataVersion, dataVersion)
                  .SetProperty(t => t.LastModifiedDate, now),
            ct);
    }

    // A task that left the running states has no live owner: its lease is cleared so a stale one can never be mistaken for a running task's.
    private Task<int> UpdateToTerminalAsync(Expression<Func<Persistence.Entities.Deployments.ServerTask, bool>> row, string newState, DateTimeOffset now, byte[] dataVersion, CancellationToken ct)
    {
        return _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            row,
            s => s.SetProperty(t => t.State, newState)
                  .SetProperty(t => t.ResumeOnRedelivery, false)
                  .SetProperty(t => t.DataVersion, dataVersion)
                  .SetProperty(t => t.LastModifiedDate, now)
                  .SetProperty(t => t.CompletedTime, now)
                  .SetProperty(t => t.LeaseOwner, (string)null)
                  .SetProperty(t => t.LeaseRenewedAt, (DateTimeOffset?)null),
            ct);
    }

    // The claim stamps the claiming run's lease in the same statement, on the database clock, so there is no unleased window between claiming and the first renewal.
    private Task<int> UpdateToExecutingAsync(Expression<Func<Persistence.Entities.Deployments.ServerTask, bool>> row, string newState, string owner, DateTimeOffset now, byte[] dataVersion, CancellationToken ct)
    {
        return _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            row,
            s => s.SetProperty(t => t.State, newState)
                  .SetProperty(t => t.ResumeOnRedelivery, false)
                  .SetProperty(t => t.DataVersion, dataVersion)
                  .SetProperty(t => t.LastModifiedDate, now)
                  .SetProperty(t => t.StartTime, now)
                  .SetProperty(t => t.LeaseOwner, owner)
                  .SetProperty(t => t.LeaseRenewedAt, t => DateTimeOffset.UtcNow),
            ct);
    }

    private Task<int> UpdateToPausedAsync(Expression<Func<Persistence.Entities.Deployments.ServerTask, bool>> row, string newState, DateTimeOffset now, byte[] dataVersion, bool resumeOnRedelivery, CancellationToken ct)
    {
        return _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            row,
            s => s.SetProperty(t => t.State, newState)
                  .SetProperty(t => t.ResumeOnRedelivery, resumeOnRedelivery)
                  .SetProperty(t => t.DataVersion, dataVersion)
                  .SetProperty(t => t.LastModifiedDate, now)
                  .SetProperty(t => t.LeaseOwner, (string)null)
                  .SetProperty(t => t.LeaseRenewedAt, (DateTimeOffset?)null),
            ct);
    }

    // The row is in the expected state but belongs to another run's lease: that is "not held", distinct from a state mismatch.
    private async Task ThrowTransitionErrorAsync(int taskId, string expectedCurrentState, string newState, string leaseOwner, CancellationToken cancellationToken)
    {
        var task = await _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(t => t.Id == taskId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (task == null)
            throw new ServerTaskNotFoundException(taskId);

        if (leaseOwner != null && IsRunOwned(expectedCurrentState) && string.Equals(task.State, expectedCurrentState, StringComparison.OrdinalIgnoreCase))
            throw new ServerTaskLeaseNotHeldException(taskId, leaseOwner, task.LeaseOwner);

        throw new ServerTaskStateTransitionException(task.State, newState);
    }

    public async Task<List<Persistence.Entities.Deployments.ServerTask>> GetAllServerTasksAsync(CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.ServerTask> GetServerTaskByIdAsync(int taskId, CancellationToken cancellationToken = default)
    {
        return await _repository.GetByIdAsync<Persistence.Entities.Deployments.ServerTask>(taskId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.ServerTask> GetServerTaskByIdNoTrackingAsync(int taskId, CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(t => t.Id == taskId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> IsCancelRequestedAsync(int serverTaskId, CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(t => t.Id == serverTaskId && t.State == TaskState.Cancelling)
            .AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> HasActiveTaskWithTagAsync(string tag, int excludeId, CancellationToken cancellationToken = default)
    {
        // "Active" mirrors the ux_server_task_active_per_tag index filter: a Paused/Cancelling
        // task still holds the slot because its in-flight agent script may be running.
        return await _repository.AnyAsync<Persistence.Entities.Deployments.ServerTask>(
            t => t.ConcurrencyTag == tag && t.Id != excludeId
                 && (t.State == TaskState.Executing || t.State == TaskState.Paused || t.State == TaskState.Cancelling),
            cancellationToken).ConfigureAwait(false);
    }

    // Imported = the source map recorded this task as Created by an Octopus import. A Reused row never counts.
    public async Task<bool> IsImportedAsync(int serverTaskId, CancellationToken cancellationToken = default)
    {
        var importedTaskIds = OctopusImportSourceMapQueries.CreatedDestinationIds(_repository.QueryNoTracking<Persistence.Entities.Deployments.OctopusImportSourceMap>(), OctopusResourceKind.ServerTask);

        return await importedTaskIds.AnyAsync(id => id == serverTaskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetJobIdAsync(int taskId, string jobId, CancellationToken cancellationToken = default)
    {
        await _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            t => t.Id == taskId,
            s => s.SetProperty(t => t.JobId, jobId),
            cancellationToken).ConfigureAwait(false);
    }

    public Task ReplaceJobIdAsync(int taskId, string expectedJobId, string jobId, CancellationToken ct)
    {
        return _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            task => task.Id == taskId && task.JobId == expectedJobId,
            setters => setters.SetProperty(task => task.JobId, jobId),
            ct);
    }

    public async Task SetErrorMessageAsync(int taskId, string errorMessage, CancellationToken cancellationToken = default)
    {
        await _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            task => task.Id == taskId,
            setters => setters
                .SetProperty(task => task.ErrorMessage, errorMessage)
                .SetProperty(task => task.HasWarningsOrErrors, true)
                .SetProperty(task => task.LastModifiedDate, DateTimeOffset.UtcNow),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> FailPendingRunbookDispatchAsync(int taskId, string errorMessage, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var dataVersion = Guid.NewGuid().ToByteArray();
        var rows = await _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            task => task.Id == taskId
                    && task.ServerTaskType == RunbookTaskTypes.Runbook
                    && task.State == TaskState.Pending,
            setters => setters
                .SetProperty(task => task.State, TaskState.Failed)
                .SetProperty(task => task.BusinessProcessState, TaskState.Failed)
                .SetProperty(task => task.ErrorMessage, errorMessage)
                .SetProperty(task => task.HasWarningsOrErrors, true)
                .SetProperty(task => task.CompletedTime, now)
                .SetProperty(task => task.LastModifiedDate, now)
                .SetProperty(task => task.DataVersion, dataVersion),
            cancellationToken).ConfigureAwait(false);

        return rows == 1;
    }

    public async Task SetHasPendingInterruptionsAsync(int taskId, bool hasPending, CancellationToken cancellationToken = default)
    {
        await _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            t => t.Id == taskId,
            s => s.SetProperty(t => t.HasPendingInterruptions, hasPending).SetProperty(t => t.LastModifiedDate, DateTimeOffset.UtcNow),
            cancellationToken).ConfigureAwait(false);

        _live?.Changed(LiveTopic.ServerTask(taskId));
    }

    public async Task<(int TotalCount, List<Persistence.Entities.Deployments.ServerTask> Items)> GetServerTasksByProjectAsync(int projectId, string state, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = await BuildProjectTaskQueryAsync(projectId, state, cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        var items = await query
            .OrderByDescending(t => t.QueueTime)
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return (totalCount, items);
    }

    public async Task<PagedResult<Persistence.Entities.Deployments.ServerTask>> GetServerTaskPageAsync(ListServerTasksRequest request, CancellationToken cancellationToken = default)
    {
        var query = await BuildProjectTaskQueryAsync(request.ProjectId, request.State, cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderByDescending(t => t.QueueTime).ThenByDescending(t => t.Id).Skip(request.Skip).Take(request.Take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Persistence.Entities.Deployments.ServerTask> { Items = items, TotalCount = totalCount };
    }

    // Project task lists share these filters; Runbook tasks are listed through Runbook history.
    private async Task<IQueryable<Persistence.Entities.Deployments.ServerTask>> BuildProjectTaskQueryAsync(int projectId, string state, CancellationToken cancellationToken)
    {
        var query = _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(
            t => t.ProjectId == projectId && t.ServerTaskType != RunbookTaskTypes.Runbook);

        if (!string.IsNullOrEmpty(state))
            query = query.Where(t => t.State == state);

        return await _scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);
    }
}
