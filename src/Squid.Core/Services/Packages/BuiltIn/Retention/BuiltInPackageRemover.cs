using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>The index side of deleting versions. A sibling of <see cref="IBuiltInPackageDataProvider"/> so that interface does not widen.</summary>
public interface IBuiltInPackageRemover : IScopedDependency
{
    Task<BuiltInPackage> FindAsync(int id, CancellationToken ct);

    /// <summary>
    /// Deletes the row unless a release selects its version, and says whether it did. The release check is part of the DELETE itself (the very predicate of
    /// <c>ReleaseSelectionSql</c>, as the replace of a version uses), so a release created a moment ago still stops it.
    /// </summary>
    Task<bool> DeleteIfUnusedAsync(int id, CancellationToken ct);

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

    public async Task<bool> DeleteIfUnusedAsync(int id, CancellationToken ct)
    {
        var notSelected = $"NOT {ReleaseSelectionSql.Selects("builtin_package.feed_id", "builtin_package.package_id", "builtin_package.version")}";

        var deleted = await repository.Database.ExecuteSqlRawAsync($"DELETE FROM builtin_package WHERE id = {{0}} AND {notSelected}", [id], ct).ConfigureAwait(false);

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
