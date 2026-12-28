using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

// Package ids are ASCII (see BuiltInPackageIds), so every lowering of an id done here in C# uses the invariant culture and agrees with lower() in the database.
public class BuiltInPackageDataProvider(IRepository repository, IUnitOfWork unitOfWork) : IBuiltInPackageDataProvider, IPackageStoreUsage
{
    public async Task<string> ResolveCanonicalIdAsync(int feedId, string packageId, CancellationToken ct)
    {
        await repository.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO builtin_package_name (feed_id, package_id) VALUES ({feedId}, {packageId}) ON CONFLICT (feed_id, lower(package_id)) DO NOTHING", ct).ConfigureAwait(false);

        return await repository.Database.SqlQuery<string>($"SELECT package_id AS \"Value\" FROM builtin_package_name WHERE feed_id = {feedId} AND lower(package_id) = lower({packageId})").SingleAsync(ct).ConfigureAwait(false);
    }

    public Task<BuiltInPackage> GetAsync(int feedId, string packageId, string version, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();

        return repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId && p.PackageId.ToLower() == lowered && p.Version == version).FirstOrDefaultAsync(ct);
    }

    public Task<List<BuiltInPackage>> ListVersionsAsync(int feedId, string packageId, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();

        return repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId && p.PackageId.ToLower() == lowered).OrderByDescending(p => p.PublishedDate).ThenByDescending(p => p.Id).ToListAsync(ct);
    }

    public Task<List<BuiltInPackage>> ListNewestAsync(int feedId, string packageId, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();
        var numbered = lowered + "-";

        return repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId && (p.PackageId.ToLower() == lowered || p.PackageId.ToLower().StartsWith(numbered)))
            .GroupBy(p => p.PackageId.ToLower())
            .Select(versions => versions.OrderByDescending(p => p.PublishedDate).ThenByDescending(p => p.Id).First())
            .ToListAsync(ct);
    }

    public async Task<List<BuiltInPackageDto>> ListPackagesAsync(int feedId, string filter, int take, CancellationToken ct)
    {
        var lowered = filter?.Trim().ToLowerInvariant() ?? string.Empty;

        return await repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId && p.PackageId.ToLower().Contains(lowered))
            .GroupBy(p => p.PackageId)
            .Select(g => new BuiltInPackageDto { PackageId = g.Key, VersionCount = g.Count(), LastPublishedDate = g.Max(p => p.PublishedDate) })
            .OrderBy(p => p.PackageId)
            .Take(take)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task InsertAsync(BuiltInPackage package, CancellationToken ct)
    {
        await repository.InsertAsync(package, ct).ConfigureAwait(false);

        try
        {
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new PackageVersionAlreadyExistsException(package.PackageId, package.Version);
        }
    }

    // The release check is part of the UPDATE itself, so a release that selected this version while the (possibly long) file write was going on still stops the
    // overwrite, which a check made before the write cannot do. The row is taken first, so a release being created right now does too. The predicate is the one of IBuiltInPackageUsage: both take it from ReleaseSelectionSql.
    public async Task ReplaceContentAsync(int id, BuiltInPackage content, CancellationToken ct)
    {
        var notSelected = $"NOT {ReleaseSelectionSql.Selects("builtin_package.feed_id", "builtin_package.package_id", "builtin_package.version")}";

        var sql = $$"""
            {{BuiltInPackageVersionLock.TakeRowSql}}
            UPDATE builtin_package SET file_extension = {1}, size_bytes = {2}, sha256 = {3}, content_fingerprint = {4},
                store_id = {5}, blob_key = {6}, published_date = {7}, published_by = {8}, source = {9},
                facts = {10}::jsonb, delete_after_deploy = {11}, origin = {12}::jsonb, public_values = {13}::jsonb, blob_deleted_date = NULL
            WHERE id = {0} AND {{notSelected}}
            """;

        var updated = await WaitForReleasesAsync(content, () => repository.Database.ExecuteSqlRawAsync(sql, [id, content.FileExtension, content.SizeBytes, content.Sha256, content.ContentFingerprint, content.StoreId, content.BlobKey, content.PublishedDate, content.PublishedBy, content.Source, content.Facts, content.DeleteAfterDeploy, content.Origin, content.PublicValues], ct)).ConfigureAwait(false);

        if (updated == 0)
            throw new PackageVersionInUseException(content.PackageId, content.Version);
    }

    private static async Task<int> WaitForReleasesAsync(BuiltInPackage content, Func<Task<int>> replace)
    {
        try
        {
            return await replace().ConfigureAwait(false);
        }
        catch (Exception ex) when (BuiltInPackageVersionLock.IsHeld(ex))
        {
            throw new PackageVersionBusyException(content.PackageId, content.Version);
        }
    }

    // The fingerprint check is part of the UPDATE, so two pushes of different content racing to restore one version can never both win, and a restore never gives a
    // release other files than the ones it recorded.
    public async Task RestoreContentAsync(int id, BuiltInPackage content, CancellationToken ct)
    {
        var updated = await repository.Database.ExecuteSqlRawAsync("""
            UPDATE builtin_package SET file_extension = {0}, size_bytes = {1}, sha256 = {2}, store_id = {3}, blob_key = {4},
                published_date = {5}, published_by = {6}, source = {7}, facts = {8}::jsonb, delete_after_deploy = {9}, origin = {12}::jsonb, public_values = {13}::jsonb, blob_deleted_date = NULL
            WHERE id = {10} AND blob_deleted_date IS NOT NULL AND content_fingerprint = {11}
            """, [content.FileExtension, content.SizeBytes, content.Sha256, content.StoreId, content.BlobKey, content.PublishedDate, content.PublishedBy, content.Source, content.Facts, content.DeleteAfterDeploy, id, content.ContentFingerprint, content.Origin, content.PublicValues], ct).ConfigureAwait(false);

        if (updated == 0)
            throw new PackageVersionAlreadyExistsException(content.PackageId, content.Version);
    }

    public Task LearnAsync(BuiltInPackage package, CancellationToken ct)
    {
        return repository.Database.ExecuteSqlInterpolatedAsync($"UPDATE builtin_package SET facts = {package.Facts}::jsonb, public_values = {package.PublicValues}::jsonb WHERE id = {package.Id} AND sha256 = {package.Sha256}", ct);
    }

    public async Task<bool> KeepAsync(int id, CancellationToken ct)
    {
        var updated = await repository.Database.ExecuteSqlInterpolatedAsync($"UPDATE builtin_package SET delete_after_deploy = false WHERE id = {id} AND blob_deleted_date IS NULL", ct).ConfigureAwait(false);

        return updated > 0;
    }

    public Task<bool> HoldsFilesAsync(int storeId, CancellationToken ct)
    {
        return repository.QueryNoTracking<BuiltInPackage>(p => p.StoreId == storeId && p.BlobDeletedDate == null).AnyAsync(ct);
    }
}
