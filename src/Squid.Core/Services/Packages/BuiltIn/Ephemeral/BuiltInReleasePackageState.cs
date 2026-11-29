using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;

namespace Squid.Core.Services.Packages.BuiltIn.Ephemeral;

/// <summary>One package a release selects whose built-in version is no longer stored.</summary>
public sealed class BuiltInSelectionNoLongerStored
{
    public int SelectionId { get; set; }

    public string ActionName { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }
}

/// <summary>Which of a release's built-in packages had their file removed after their deployments, so the release cannot be deployed until they are uploaded again.</summary>
public interface IBuiltInReleasePackageState : IScopedDependency
{
    Task<List<BuiltInSelectionNoLongerStored>> ListNoLongerStoredAsync(int releaseId, CancellationToken ct);
}

public sealed class BuiltInReleasePackageState(IRepository repository) : IBuiltInReleasePackageState
{
    // Only a selection whose reference name is the package id is matched: a variable or free-text reference cannot be resolved to one package before the deployment
    // runs, and the acquisition reports a removed file for it then.
    public Task<List<BuiltInSelectionNoLongerStored>> ListNoLongerStoredAsync(int releaseId, CancellationToken ct)
    {
        return repository.Database.SqlQueryRaw<BuiltInSelectionNoLongerStored>("""
            SELECT r.id AS selection_id, r.action_name, b.package_id, b.version
            FROM release_selected_package r
            JOIN builtin_package b ON b.feed_id = r.feed_id AND b.version = r.version AND lower(b.package_id) = lower(r.package_reference_name)
            WHERE r.release_id = {0} AND b.blob_deleted_date IS NOT NULL
            ORDER BY r.id
            """, releaseId).ToListAsync(ct);
    }
}
