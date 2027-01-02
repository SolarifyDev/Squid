using System.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Squid.Core.Services.DeploymentExecution;

namespace Squid.Core.Services.Deployments.ServerTask;

public partial class ServerTaskDataProvider
{
    private const int TriggerExecutionLockNamespace = 0x53515445;
    internal static readonly TimeSpan TriggerExecutionLockWaitTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TriggerExecutionLockPollInterval = TimeSpan.FromMilliseconds(100);

    public Task<bool> IsCancellationRequestedAsync(int taskId, CancellationToken ct) =>
        _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(task =>
            task.Id == taskId && (task.State == TaskState.Cancelling || task.State == TaskState.Cancelled)).AnyAsync(ct);

    public async Task<bool> TryClaimUnleasedCancellationAsync(int taskId, string leaseOwner, CancellationToken ct)
    {
        var claimed = await _repository.ExecuteUpdateAsync<Persistence.Entities.Deployments.ServerTask>(
            t => t.Id == taskId && t.IsTriggerTask && t.State == TaskState.Cancelling && t.LeaseOwner == null,
            s => s.SetProperty(t => t.LeaseOwner, leaseOwner).SetProperty(t => t.LeaseRenewedAt, t => DateTimeOffset.UtcNow),
            ct).ConfigureAwait(false);

        return claimed == 1;
    }

    // Pin the scoped connection for this delivery. Pipeline transactions may still commit independently.
    // PostgreSQL releases a session lock when the worker's database connection disappears.
    public async Task RunWithTriggerTaskLockAsync(int taskId, bool waitForOwner, Func<Task> run, CancellationToken ct)
    {
        var database = _repository.Database;
        await database.OpenConnectionAsync(ct).ConfigureAwait(false);

        try
        {
            await RunOnLockedConnectionAsync(database, taskId, waitForOwner, run, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await database.CloseConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Deploy] Failed to close connection after releasing trigger task lock for task {TaskId}", taskId);
            }
        }
    }

    private static async Task RunOnLockedConnectionAsync(DatabaseFacade database, int taskId, bool waitForOwner, Func<Task> run, CancellationToken ct)
    {
        var acquired = false;

        try
        {
            acquired = waitForOwner
                ? await WaitForTriggerTaskLockAsync(database, taskId, ct).ConfigureAwait(false)
                : await TryAcquireTriggerTaskLockAsync(database, taskId, ct).ConfigureAwait(false);

            if (acquired)
            {
                await run().ConfigureAwait(false);
                return;
            }

            if (waitForOwner)
                throw new DeploymentRequeueUnavailableException($"Timed out waiting for previous owner to release trigger task lock for task {taskId}.");
        }
        finally
        {
            if (acquired)
                await TryReleaseTriggerTaskLockAsync(database, taskId).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitForTriggerTaskLockAsync(DatabaseFacade database, int taskId, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TriggerExecutionLockWaitTimeout;

        while (true)
        {
            if (await TryAcquireTriggerTaskLockAsync(database, taskId, ct).ConfigureAwait(false))
                return true;

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return false;

            var delay = remaining < TriggerExecutionLockPollInterval ? remaining : TriggerExecutionLockPollInterval;
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static Task<bool> TryAcquireTriggerTaskLockAsync(DatabaseFacade database, int taskId, CancellationToken ct) =>
        database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({TriggerExecutionLockNamespace}, {taskId}) AS \"Value\"")
            .SingleAsync(ct);

    private static async Task TryReleaseTriggerTaskLockAsync(DatabaseFacade database, int taskId)
    {
        try
        {
            if (database.GetDbConnection().State != ConnectionState.Open) return;

            await database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({TriggerExecutionLockNamespace}, {taskId})", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to unlock trigger task advisory lock for task {TaskId}", taskId);
        }
    }
}
