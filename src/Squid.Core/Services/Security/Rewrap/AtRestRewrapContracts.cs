namespace Squid.Core.Services.Security.Rewrap;

public sealed record AtRestRewrapTargetResult(string TargetName, int RewrappedCount, int RemainingCount, int FailedCount = 0);

public sealed record AtRestRewrapSummary(bool Skipped, IReadOnlyList<AtRestRewrapTargetResult> Targets);

/// <summary>
/// One table/domain target participating in <see cref="IAtRestRewrapService"/>.
/// Implementations must be idempotent, concurrency-safe (locking or compare-and-set), fault-isolated, and cancellation-aware.
/// </summary>
public interface IAtRestRewrapTarget : IScopedDependency
{
    string Name { get; }

    Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default);
}

/// <summary>
/// Marks targets whose writers always use V3. They can rotate keys while the rest of the deployment still writes V2.
/// </summary>
public interface IV3OnlyAtRestRewrapTarget : IAtRestRewrapTarget
{
}

public interface IAtRestRewrapService : IScopedDependency
{
    Task<AtRestRewrapSummary> ExecuteAsync(CancellationToken cancellationToken = default);
}
