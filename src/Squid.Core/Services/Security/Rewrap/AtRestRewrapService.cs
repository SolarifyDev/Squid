using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Re-encrypts stored at-rest secrets that are not in the active envelope format + active master key ID
/// (e.g. V1/V2 → V3 after rollout, or retired keyId → active keyId during master-key rotation).
/// Gated on both <c>Security:VariableEncryption:WriteFormat=V3</c> and a strong active master key
/// (so nothing is rewritten until the fleet reads V3, and weak-key V2 fallbacks never trigger a
/// server_secret restart-wipe loop or downgrade existing V3 ciphertexts back to V2).
/// Serialized cluster-wide via <see cref="IAtRestRewrapLock"/> so overlapping recurring runs never duplicate work.
/// <para>Note on key rotation: immutable historical snapshots (<c>DeploymentProcessSnapshot</c>) and active deployment
/// payloads/checkpoints are not rewritten by this job; retain retired read-only keys in <c>Security:VariableEncryption:Keys</c>
/// until those snapshots/deployments expire.</para>
/// </summary>
public sealed class AtRestRewrapService(
    SecuritySetting securitySetting,
    Lazy<IEnumerable<IAtRestRewrapTarget>> targets,
    IAtRestRewrapLock rewrapLock = null,
    Lazy<IMasterKeyProvider> masterKeyProvider = null) : IAtRestRewrapService
{
    internal const int DefaultBatchSize = 50;
    internal const int DefaultBatchDelayMs = 100;

    public async Task<AtRestRewrapSummary> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!VariableEncryptionService.ResolveWriteFormat(securitySetting.WriteFormat))
            return new AtRestRewrapSummary(Skipped: true, Targets: []);

        var provider = masterKeyProvider?.Value ?? new ConfigurationMasterKeyProvider(securitySetting);
        var activeKey = provider.GetActiveKey();
        if (!activeKey.IsStrongKey)
        {
            Log.Warning(
                "At-rest rewrap skipped: Security:VariableEncryption:WriteFormat is V3, but active master key (keyId={KeyId}) is weak or empty (V3 writes are inactive).",
                activeKey.KeyId);
            return new AtRestRewrapSummary(Skipped: true, Targets: []);
        }

        IAsyncDisposable lockHandle = null;
        if (rewrapLock != null)
        {
            lockHandle = await rewrapLock.TryAcquireAsync(cancellationToken).ConfigureAwait(false);
            if (lockHandle == null)
            {
                Log.Information("At-rest rewrap skipped because another worker already holds the cluster rewrap lock.");
                return new AtRestRewrapSummary(Skipped: true, Targets: []);
            }
        }

        await using (lockHandle)
        {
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
}
