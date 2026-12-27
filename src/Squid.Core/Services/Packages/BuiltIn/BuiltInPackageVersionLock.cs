using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>
/// Keeps the stored versions a release is about to select as they are until the caller's transaction ends. Whoever deletes or overwrites a version takes its row first
/// (<see cref="TakeRowSql"/>) and only then looks for a release that selects it, so of the two the one that comes second always sees what the first did.
/// </summary>
public interface IBuiltInPackageVersionLock : IScopedDependency
{
    /// <summary>Holds every stored version the selections rely on, as <c>ReleaseSelectionSql</c> tells it. Selections of nothing stored hold nothing. Needs an open transaction.</summary>
    Task HoldAsync(IReadOnlyCollection<ReleaseSelectedPackage> selections, CancellationToken ct);
}

public sealed class BuiltInPackageVersionLock(IRepository repository) : IBuiltInPackageVersionLock
{
    /// <summary>
    /// Goes before a DELETE or UPDATE of the row <c>{0}</c> that refuses a selected version, in the same command: PostgreSQL runs the two as one transaction and gives each
    /// a fresh look at the data. One statement is not enough: after waiting for a lock that changed nothing it goes on with what it saw before the wait.
    /// </summary>
    internal const string TakeRowSql = "SELECT set_config('lock_timeout', '5s', true); SELECT 1 FROM builtin_package WHERE id = {0} FOR UPDATE; ";

    /// <summary>As <see cref="TakeRowSql"/> for work nobody waits for: it fails at once (<see cref="IsHeld"/>) when a release holds the row, so the row is left for the next run.</summary>
    internal const string TakeFreeRowSql = "SELECT 1 FROM builtin_package WHERE id = {0} FOR UPDATE NOWAIT; ";

    private static readonly string HoldSql = $$"""
        SELECT 1 FROM builtin_package b
        WHERE b.feed_id = ANY({0}) AND EXISTS (SELECT 1 FROM unnest({0}, {1}, {2}) AS s(feed_id, version, package_reference_name) WHERE {{ReleaseSelectionSql.Matches("s", "b.feed_id", "b.package_id", "b.version")}})
        ORDER BY b.id FOR KEY SHARE
        """;

    /// <summary>True when a row could not be taken because a release that is being made holds it.</summary>
    internal static bool IsHeld(Exception exception) => PostgresTransientFailureClassifier.SqlStateOf(exception) == PostgresErrorCodes.LockNotAvailable;

    public async Task HoldAsync(IReadOnlyCollection<ReleaseSelectedPackage> selections, CancellationToken ct)
    {
        if (repository.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Holding package versions needs an open transaction: without one they are let go at once");

        var feeds = selections.Select(s => s.FeedId).ToArray();
        var versions = selections.Select(s => s.Version).ToArray();
        var references = selections.Select(s => s.PackageReferenceName).ToArray();

        await repository.Database.ExecuteSqlRawAsync(HoldSql, [feeds, versions, references], ct).ConfigureAwait(false);
    }
}
