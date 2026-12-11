using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookRetentionService : IScopedDependency
{
    Task EnforceAsync(CancellationToken ct);
}

public sealed class RunbookRetentionService(
    IRepository repository,
    IGenericDataProvider transactions,
    RunbookHistoryDataProvider history) : IRunbookRetentionService
{
    private static readonly RunbookRunRetentionPolicy ServerDefault = new(RunbookRunRetentionMode.Runs, 100);
    private const int BatchSize = 100;

    public async Task EnforceAsync(CancellationToken ct)
    {
        var afterId = 0;
        while (true)
        {
            var batch = await repository.QueryNoTracking<Runbook>(runbook => runbook.Id > afterId)
                .OrderBy(runbook => runbook.Id).Select(runbook => runbook.Id).Take(BatchSize)
                .ToListAsync(ct).ConfigureAwait(false);
            if (batch.Count == 0) return;

            foreach (var runbookId in batch)
            {
                try
                {
                    await transactions.ExecuteInTransactionAsync(token => EnforceForRunbookAsync(runbookId, token), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Error(ex, "Runbook history retention failed for Runbook {RunbookId}", runbookId);
                }
            }

            afterId = batch[^1];
        }
    }

    private async Task EnforceForRunbookAsync(int id, CancellationToken ct)
    {
        if (!await history.LockRunbookAsync(id, ct).ConfigureAwait(false)) return;

        var runbook = await repository.QueryNoTracking<Runbook>(r => r.Id == id).SingleAsync(ct).ConfigureAwait(false);
        var policy = runbook.RunRetentionPolicy;
        if (policy == null || policy.Mode == RunbookRunRetentionMode.Default)
        {
            var space = await history.ReadSpaceForRetentionAsync(runbook.SpaceId, ct).ConfigureAwait(false);
            policy = space?.DefaultRunbookRunRetentionPolicy ?? ServerDefault;
            if (policy.Mode == RunbookRunRetentionMode.Default) policy = ServerDefault;
        }

        EnsureValid(policy, nameof(Runbook.RunRetentionPolicy));
        if (policy.Mode == RunbookRunRetentionMode.Forever) return;

        var now = DateTimeOffset.UtcNow;
        var byCount = policy.Mode == RunbookRunRetentionMode.Runs;
        var keepCount = byCount ? policy.Quantity.Value : 1;
        var cutoff = byCount ? DateTimeOffset.MaxValue : now.AddDays(-Math.Min(policy.Quantity.Value, (now - DateTimeOffset.MinValue).Days));
        var taskIds = await history.GetExpiredTaskIdsAsync(runbook, keepCount, cutoff, ct).ConfigureAwait(false);
        await history.DeleteRunsAsync(id, taskIds, ct).ConfigureAwait(false);
        await history.DeleteUnreferencedSnapshotsAsync(runbook, ct).ConfigureAwait(false);
    }

    internal static void EnsureValid(RunbookRunRetentionPolicy policy, string field)
    {
        var valid = policy.Mode switch
        {
            RunbookRunRetentionMode.Default or RunbookRunRetentionMode.Forever => policy.Quantity == null,
            RunbookRunRetentionMode.Runs or RunbookRunRetentionMode.Days => policy.Quantity > 0,
            _ => false
        };

        if (!valid)
            throw new RunbookValidationException("runbook.invalid_retention_policy", field,
                "Choose the default policy, keep runs forever, or enter a positive number of runs or days.");
    }
}
