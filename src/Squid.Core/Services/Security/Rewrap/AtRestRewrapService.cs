using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Re-encrypts stored at-rest secrets that are not in the active envelope format + active master key ID
/// (e.g. V1/V2 → V3 after rollout, or retired keyId → active keyId during master-key rotation).
/// Gated on <c>Security:VariableEncryption:WriteFormat=V3</c> so nothing is rewritten until the fleet reads V3.
/// </summary>
public sealed class AtRestRewrapService(
    SecuritySetting securitySetting,
    Lazy<IEnumerable<IAtRestRewrapTarget>> targets) : IAtRestRewrapService
{
    internal const int DefaultBatchSize = 50;
    internal const int DefaultBatchDelayMs = 100;

    public async Task<AtRestRewrapSummary> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!VariableEncryptionService.ResolveWriteFormat(securitySetting.WriteFormat))
            return new AtRestRewrapSummary(Skipped: true, Targets: []);

        var maxBatches = securitySetting.RewrapBatchSize ?? DefaultBatchSize;
        var batchDelay = TimeSpan.FromMilliseconds(securitySetting.RewrapBatchDelayMs ?? DefaultBatchDelayMs);
        var results = new List<AtRestRewrapTargetResult>();

        foreach (var target in targets.Value.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await target.RewrapAsync(maxBatches, batchDelay, cancellationToken).ConfigureAwait(false);
            results.Add(result);

            if (result.RewrappedCount > 0 || result.RemainingCount > 0 || result.FailedCount > 0)
            {
                Log.Information(
                    "At-rest rewrap target {TargetName}: rewrapped {RewrappedCount} values, {RemainingCount} remaining, {FailedCount} failed",
                    result.TargetName, result.RewrappedCount, result.RemainingCount, result.FailedCount);
            }
        }

        return new AtRestRewrapSummary(Skipped: false, Targets: results);
    }
}
