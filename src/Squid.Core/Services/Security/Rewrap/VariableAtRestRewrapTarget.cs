using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Rewraps non-current sensitive <see cref="Variable"/> values in batches per <c>VariableSetId</c>
/// under the existing variable-set lock (<see cref="IVariableDataProvider.ExecuteWithVariableSetLockedAsync{T}"/>),
/// using compare-and-set updates so concurrent user saves or secret fills never lose data.
/// </summary>
public sealed class VariableAtRestRewrapTarget(
    IRepository repository,
    IVariableDataProvider variableDataProvider,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "variable";

    public async Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var candidateSetIds = await FindVariableSetIdsNeedingRewrapAsync(cancellationToken).ConfigureAwait(false);
        if (candidateSetIds.Count == 0)
            return new AtRestRewrapTargetResult(Name, RewrappedCount: 0, RemainingCount: 0);

        var setsToProcess = candidateSetIds.Take(maxBatches).ToList();
        var rewrapped = 0;

        for (var i = 0; i < setsToProcess.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var setId = setsToProcess[i];
            rewrapped += await RewrapSetAsync(setId, cancellationToken).ConfigureAwait(false);

            if (batchDelay > TimeSpan.Zero && i + 1 < setsToProcess.Count)
                await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
        }

        var remaining = await CountRemainingAsync(cancellationToken).ConfigureAwait(false);
        return new AtRestRewrapTargetResult(Name, rewrapped, remaining);
    }

    private Task<int> RewrapSetAsync(int variableSetId, CancellationToken cancellationToken)
        => variableDataProvider.ExecuteWithVariableSetLockedAsync(variableSetId, async ct =>
        {
            var stored = await variableDataProvider.GetStoredVariablesByVariableSetIdAsync(variableSetId, ct).ConfigureAwait(false);
            var stale = stored
                .Where(v => v.IsSensitive && !string.IsNullOrEmpty(v.Value) && !encryptionService.IsCurrentFormatAndKey(v.Value))
                .ToList();

            if (stale.Count == 0) return 0;

            var decrypted = await encryptionService.DecryptSensitiveVariablesAsync(stale, variableSetId, ct).ConfigureAwait(false);
            var reencrypted = await encryptionService.EncryptSensitiveVariablesAsync(decrypted, variableSetId, ct).ConfigureAwait(false);

            var updated = 0;
            for (var i = 0; i < stale.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var id = stale[i].Id;
                var previousCiphertext = stale[i].Value;
                var nextCiphertext = reencrypted[i].Value;

                if (string.Equals(previousCiphertext, nextCiphertext, StringComparison.Ordinal))
                    continue;

                updated += await repository.ExecuteUpdateAsync<Variable>(
                    v => v.Id == id && v.Value == previousCiphertext,
                    setters => setters.SetProperty(v => v.Value, nextCiphertext),
                    ct).ConfigureAwait(false);
            }

            return updated;
        }, cancellationToken);

    private async Task<List<int>> FindVariableSetIdsNeedingRewrapAsync(CancellationToken cancellationToken)
    {
        var sensitiveRows = await repository.QueryNoTracking<Variable>(v => v.IsSensitive && v.Value != null && v.Value != "")
            .Select(v => new { v.VariableSetId, v.Value })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return sensitiveRows
            .Where(row => !encryptionService.IsCurrentFormatAndKey(row.Value))
            .Select(row => row.VariableSetId)
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    private async Task<int> CountRemainingAsync(CancellationToken cancellationToken)
    {
        var sensitiveValues = await repository.QueryNoTracking<Variable>(v => v.IsSensitive && v.Value != null && v.Value != "")
            .Select(v => v.Value)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return sensitiveValues.Count(value => !encryptionService.IsCurrentFormatAndKey(value));
    }
}
