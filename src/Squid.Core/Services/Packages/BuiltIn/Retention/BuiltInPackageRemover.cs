using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.PublicValueChecks;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>The index side of deleting versions. A sibling of <see cref="IBuiltInPackageDataProvider"/> so that interface does not widen.</summary>
public interface IBuiltInPackageRemover : IScopedDependency
{
    Task<BuiltInPackage> FindAsync(int id, CancellationToken ct);

    /// <summary>
    /// Deletes the row unless a release selects its version, and says whether it did. The release check is part of the DELETE itself (the very predicate of
    /// <c>ReleaseSelectionSql</c>, as the replace of a version uses), made after taking the row, so a release created a moment ago or being created right now still stops it.
    /// It waits a few seconds for a release being created, then throws what <see cref="BuiltInPackageVersionLock.IsHeld"/> tells.
    /// </summary>
    Task<bool> DeleteIfUnusedAsync(int id, CancellationToken ct);

    /// <summary>As <see cref="DeleteIfUnusedAsync"/>, without waiting: a version a release being created holds is left alone.</summary>
    Task<bool> DeleteIfFreeAsync(int id, CancellationToken ct);

    /// <summary>As <see cref="DeleteIfUnusedAsync"/>, and only while the row is the newest of its package and was uploaded through the app by this person since then: every condition is part of the DELETE.</summary>
    Task<bool> DeleteAppVersionIfUnusedAsync(int id, int uploadedBy, DateTimeOffset since, CancellationToken ct);

    /// <summary>
    /// True when any stored version still points at the blob. Blobs are named by content, so several versions, even of different packages, can share one. A version
    /// whose file was removed after its deployments keeps its blob key as a record, but no longer holds the file.
    /// </summary>
    Task<bool> IsBlobReferencedAsync(int storeId, string blobKey, CancellationToken ct);

    /// <summary>Every version of the feed with whether a release selects it, for retention to choose from.</summary>
    Task<List<BuiltInVersionRow>> ListVersionRowsAsync(int feedId, CancellationToken ct);
}

public sealed class BuiltInPackageRemover(IRepository repository) : IBuiltInPackageRemover
{
    public Task<BuiltInPackage> FindAsync(int id, CancellationToken ct)
    {
        return repository.QueryNoTracking<BuiltInPackage>(p => p.Id == id).FirstOrDefaultAsync(ct);
    }

    private static readonly string NotSelected = $"NOT {ReleaseSelectionSql.Selects("builtin_package.feed_id", "builtin_package.package_id", "builtin_package.version")}";

    public Task<bool> DeleteIfUnusedAsync(int id, CancellationToken ct) => DeleteAsync(BuiltInPackageVersionLock.TakeRowSql, id, ct);

    public async Task<bool> DeleteIfFreeAsync(int id, CancellationToken ct)
    {
        try
        {
            return await DeleteAsync(BuiltInPackageVersionLock.TakeFreeRowSql, id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (BuiltInPackageVersionLock.IsHeld(ex))
        {
            return false;
        }
    }

    private async Task<bool> DeleteAsync(string takeRowSql, int id, CancellationToken ct)
    {
        var deleted = await repository.Database.ExecuteSqlRawAsync($"{takeRowSql}DELETE FROM builtin_package WHERE id = {{0}} AND {NotSelected}", [id], ct).ConfigureAwait(false);

        return await ForgetWithItAsync(deleted, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAppVersionIfUnusedAsync(int id, int uploadedBy, DateTimeOffset since, CancellationToken ct)
    {
        var deleted = await repository.Database.ExecuteSqlRawAsync($$"""
            {{BuiltInPackageVersionLock.TakeRowSql}}
            DELETE FROM builtin_package WHERE id = {0} AND source = {1} AND published_by = {2} AND published_date >= {3} AND {{NotSelected}}
              AND NOT EXISTS (SELECT 1 FROM builtin_package n WHERE n.feed_id = builtin_package.feed_id AND lower(n.package_id) = lower(builtin_package.package_id) AND (n.published_date, n.id) > (builtin_package.published_date, builtin_package.id))
            """, [id, BuiltInPackageRecorder.AppSource, uploadedBy, since], ct).ConfigureAwait(false);

        return await ForgetWithItAsync(deleted, ct).ConfigureAwait(false);
    }

    // What a person confirmed of a package goes with its last version. Not only of this package: an older server that deletes one leaves it behind.
    private async Task<bool> ForgetWithItAsync(int deleted, CancellationToken ct)
    {
        if (deleted > 0) await repository.Database.ExecuteSqlRawAsync(PublicValueConfirmations.ForgetGonePackagesSql, ct).ConfigureAwait(false);

        return deleted > 0;
    }

    public Task<bool> IsBlobReferencedAsync(int storeId, string blobKey, CancellationToken ct)
    {
        return repository.QueryNoTracking<BuiltInPackage>(p => p.StoreId == storeId && p.BlobKey == blobKey && p.BlobDeletedDate == null).AnyAsync(ct);
    }

    public Task<List<BuiltInVersionRow>> ListVersionRowsAsync(int feedId, CancellationToken ct)
    {
        var inUse = ReleaseSelectionSql.Selects("b.feed_id", "b.package_id", "b.version");

        return repository.Database.SqlQueryRaw<BuiltInVersionRow>($$"""
            SELECT b.id, b.package_id, b.version, b.published_date, CASE WHEN b.blob_deleted_date IS NULL THEN b.size_bytes ELSE 0 END AS size_bytes, {{inUse}} AS in_use, b.blob_deleted_date IS NOT NULL AS file_removed
            FROM builtin_package b WHERE b.feed_id = {0}
            """, feedId).ToListAsync(ct);
    }
}
