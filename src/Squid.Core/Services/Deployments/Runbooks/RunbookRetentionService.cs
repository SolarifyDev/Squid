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
    IRunbookHistoryDataProvider history) : IRunbookRetentionService
{
    private static readonly RunbookRunRetentionPolicy ServerDefault = new(RunbookRunRetentionMode.Runs, 100);
    private const int BatchSize = 100;

    public async Task EnforceAsync(CancellationToken ct)
    {
        var afterId = 0;
        while (true)
        {
            var batch = await history.GetRunbookIdsBatchAsync(afterId, BatchSize, ct).ConfigureAwait(false);
            if (batch.Count == 0) return;

            foreach (var target in batch)
            {
                try
                {
                    await transactions.ExecuteInTransactionAsync(
                            token => EnforceForRunbookAsync(target.Id, target.SpaceId, token), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Error(ex, "Runbook history retention failed for Runbook {RunbookId}", target.Id);
                }
            }

            afterId = batch[^1].Id;
        }
    }

    private async Task EnforceForRunbookAsync(int id, int spaceId, CancellationToken ct)
    {
        // Enforce global lock order (space -> runbook) to prevent AB-BA deadlocks with SpaceService.DeleteAsync.
        var space = await history.ReadSpaceForRetentionAsync(spaceId, ct).ConfigureAwait(false);
        // Default space 1 cannot be deleted via SpaceService.DeleteAsync (DefaultSpaceDeletionException),
        // and IntegrationTestBase truncates the space table before each test class without re-seeding space 1.
        if (space == null && spaceId != 1) return;

        if (!await history.LockRunbookAsync(id, ct).ConfigureAwait(false)) return;

        var runbook = await repository.QueryNoTracking<Runbook>(r => r.Id == id).SingleAsync(ct).ConfigureAwait(false);
        if (runbook.SpaceId != spaceId) return;

        var policy = runbook.RunRetentionPolicy;
        if (policy == null || policy.Mode == RunbookRunRetentionMode.Default)
        {
            policy = space?.DefaultRunbookRunRetentionPolicy ?? ServerDefault;
            if (policy.Mode == RunbookRunRetentionMode.Default) policy = ServerDefault;
        }

        EnsureValid(policy, nameof(Runbook.RunRetentionPolicy));
        if (policy.Mode == RunbookRunRetentionMode.Forever)
        {
            await history.DeleteUnreferencedSnapshotsAsync(runbook, ct).ConfigureAwait(false);
            return;
        }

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
