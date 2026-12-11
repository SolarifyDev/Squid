using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Rewraps non-current sensitive <see cref="Variable"/> values in batches per <c>VariableSetId</c>.
/// Decryption and re-encryption run outside the database lock in a single bounded parallel pass with per-row
/// fault isolation (so legacy PBKDF2-600k decryption never blocks concurrent user saves and a corrupt row never
/// triggers duplicate PBKDF2 work), and compare-and-set updates are applied inside
/// <see cref="IVariableDataProvider.ExecuteWithVariableSetLockedAsync{T}"/> so concurrent saves or fills never lose data.
/// Bounded by both <c>maxBatches</c> (sets) and <see cref="SecuritySetting.RewrapMaxVariablesPerRun"/> (rows, enforced
/// both across and within individual large sets, counting all attempted rows including failures and lost CAS races)
/// so large legacy sets and unreadable rows never overrun the recurring job window on CPU-limited pods.
/// </summary>
public sealed class VariableAtRestRewrapTarget(
    IRepository repository,
    IVariableDataProvider variableDataProvider,
    IVariableEncryptionService encryptionService,
    SecuritySetting securitySetting = null) : IAtRestRewrapTarget
{
    internal const int DefaultMaxVariablesPerRun = 200;
    private const int DefaultMaxParallelism = 4;

    public string Name => "variable";

    public async Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var candidateSetIds = await FindVariableSetIdsNeedingRewrapAsync(cancellationToken).ConfigureAwait(false);
        if (candidateSetIds.Count == 0)
            return new AtRestRewrapTargetResult(Name, RewrappedCount: 0, RemainingCount: 0, FailedCount: 0);

        var maxVariables = securitySetting?.RewrapMaxVariablesPerRun ?? DefaultMaxVariablesPerRun;
        var rewrapped = 0;
        var failed = 0;
        var attemptedVariables = 0;
        var setsAttempted = 0;

        for (var i = 0; i < candidateSetIds.Count && setsAttempted < maxBatches && attemptedVariables < maxVariables; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var setId = candidateSetIds[i];
            var remainingBudget = maxVariables - attemptedVariables;
            var (setRewrapped, setAttempted, setFailed) = await RewrapSetAsync(setId, remainingBudget, cancellationToken).ConfigureAwait(false);
            rewrapped += setRewrapped;
            failed += setFailed;
            attemptedVariables += setAttempted;

            if (setAttempted > 0)
            {
                setsAttempted++;

                if (batchDelay > TimeSpan.Zero && setsAttempted < maxBatches && attemptedVariables < maxVariables && i + 1 < candidateSetIds.Count)
                    await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
            }
        }

        var remaining = await CountRemainingAsync(cancellationToken).ConfigureAwait(false);
        return new AtRestRewrapTargetResult(Name, rewrapped, remaining, failed);
    }

    private async Task<(int Rewrapped, int Attempted, int Failed)> RewrapSetAsync(int variableSetId, int maxVariablesBudget, CancellationToken cancellationToken)
    {
        var stored = await variableDataProvider.GetStoredVariablesByVariableSetIdAsync(variableSetId, cancellationToken).ConfigureAwait(false);
        var stale = stored
            .Where(v => v.IsSensitive && !string.IsNullOrEmpty(v.Value) && !encryptionService.IsCurrentFormatAndKey(v.Value))
            .OrderBy(v => v.Id)
            .Take(maxVariablesBudget)
            .ToList();

        if (stale.Count == 0)
            return (0, 0, 0);

        // Perform CPU-heavy decryption (legacy PBKDF2-600k) and re-encryption outside the variable-set row lock
        // in a single fault-isolated pass so background rewrap never blocks user saves and never runs PBKDF2 twice.
        var (updates, failed) = await ComputeRewrappedValuesAsync(variableSetId, stale, cancellationToken).ConfigureAwait(false);
        if (updates.Count == 0)
            return (0, stale.Count, failed);

        var updated = await variableDataProvider.ExecuteWithVariableSetLockedAsync(variableSetId, async ct =>
        {
            var count = 0;
            foreach (var (id, previousCiphertext, nextCiphertext) in updates)
            {
                ct.ThrowIfCancellationRequested();

                count += await repository.ExecuteUpdateAsync<Variable>(
                    v => v.Id == id && v.Value == previousCiphertext,
                    setters => setters.SetProperty(v => v.Value, nextCiphertext),
                    ct).ConfigureAwait(false);
            }

            return count;
        }, cancellationToken).ConfigureAwait(false);

        return (updated, stale.Count, failed);
    }

    private async Task<(List<(int Id, string PreviousCiphertext, string NextCiphertext)> Updates, int Failed)> ComputeRewrappedValuesAsync(
        int variableSetId,
        List<Variable> stale,
        CancellationToken cancellationToken)
    {
        var context = new EncryptionContext(EncryptionPurposes.Variable, variableSetId);
        var nextValues = new string[stale.Count];
        var failed = 0;
        var parallelism = ResolveParallelism();

        if (stale.Count == 1 || parallelism == 1)
        {
            for (var i = 0; i < stale.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RewrapSingleRow(variableSetId, context, stale[i], i, nextValues, ref failed);
            }
        }
        else
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken
            };

            await Parallel.ForEachAsync(Enumerable.Range(0, stale.Count), options, (i, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                RewrapSingleRow(variableSetId, context, stale[i], i, nextValues, ref failed);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        }

        var updates = new List<(int, string, string)>(stale.Count);
        for (var i = 0; i < stale.Count; i++)
        {
            var nextCiphertext = nextValues[i];
            if (nextCiphertext != null && !string.Equals(stale[i].Value, nextCiphertext, StringComparison.Ordinal))
                updates.Add((stale[i].Id, stale[i].Value, nextCiphertext));
        }

        return (updates, failed);
    }

    private void RewrapSingleRow(
        int variableSetId,
        EncryptionContext context,
        Variable variable,
        int index,
        string[] nextValues,
        ref int failed)
    {
        try
        {
            var plain = encryptionService.Decrypt(variable.Value, context);
            nextValues[index] = encryptionService.Encrypt(plain, context);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref failed);
            Log.Warning(ex,
                "At-rest rewrap skipped unreadable variable row (VariableSetId={VariableSetId}, VariableId={VariableId})",
                variableSetId, variable.Id);
        }
    }

    private int ResolveParallelism()
        => securitySetting?.MaxBatchParallelism is > 0 and var configured
            ? configured
            : Math.Max(1, Math.Min(System.Environment.ProcessorCount, DefaultMaxParallelism));

    private IQueryable<Variable> BuildStaleVariablesQuery()
    {
        var query = repository.QueryNoTracking<Variable>(v => v.IsSensitive && v.Value != null && v.Value != "");
        var currentPrefixes = encryptionService.GetCurrentEnvelopeSqlPrefixes();

        if (currentPrefixes is { Count: > 0 })
        {
            foreach (var prefix in currentPrefixes)
            {
                var p = prefix;
                query = query.Where(v => !v.Value.StartsWith(p));
            }
        }

        return query;
    }

    private async Task<List<int>> FindVariableSetIdsNeedingRewrapAsync(CancellationToken cancellationToken)
    {
        return await BuildStaleVariablesQuery()
            .Select(v => v.VariableSetId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<int> CountRemainingAsync(CancellationToken cancellationToken)
        => BuildStaleVariablesQuery().CountAsync(cancellationToken);
}
