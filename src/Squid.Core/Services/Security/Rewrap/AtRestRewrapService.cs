using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Re-encrypts stored at-rest secrets that are not in the active envelope format + active master key ID
/// (e.g. V1/V2 → V3 after rollout, or retired keyId → active keyId during master-key rotation).
/// All targets require a strong active key. During a rolling upgrade only <see cref="IV3OnlyAtRestRewrapTarget"/>
/// targets may run before <c>Security:VariableEncryption:WriteFormat=V3</c> enables V3 writes fleet-wide.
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

        var writeV3 = VariableEncryptionService.ResolveWriteFormat(securitySetting.WriteFormat);

        // A default installation without at-rest secrets must not instantiate the key provider or encryption services.
        if (!writeV3 && securitySetting.Keys is not { Count: > 0 } && string.IsNullOrWhiteSpace(securitySetting.MasterKey))
            return new AtRestRewrapSummary(Skipped: true, Targets: []);

        var provider = masterKeyProvider?.Value ?? new ConfigurationMasterKeyProvider(securitySetting);
        var activeKey = provider.GetActiveKey();
        if (!activeKey.IsStrongKey)
        {
            Log.Warning(
                "At-rest rewrap skipped: active master key (keyId={KeyId}) is weak or empty (V3 writes are inactive).",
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

            var eligibleTargets = writeV3 ? targets.Value : targets.Value.OfType<IV3OnlyAtRestRewrapTarget>();
            foreach (var target in eligibleTargets.OrderBy(t => t.Name, StringComparer.Ordinal))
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

            return new AtRestRewrapSummary(Skipped: !writeV3 && results.Count == 0, Targets: results);
        }
    }
}
