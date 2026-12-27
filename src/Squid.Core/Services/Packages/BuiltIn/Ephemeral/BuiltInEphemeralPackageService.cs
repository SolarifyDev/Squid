using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Events;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Packages.BuiltIn.Ephemeral;

/// <summary>
/// Removes the stored files of ephemeral uploads (versions pushed with <c>DeleteAfterDeploy</c>) once no deployment that uses them is still running. Only the file goes:
/// the version row stays with <c>BlobDeletedDate</c> set, and every release, deployment, server task, log and selected-package record that refers to it is left exactly
/// as it was.
/// </summary>
public interface IBuiltInEphemeralPackageService : IScopedDependency
{
    /// <summary>
    /// Called when a deployment has ended (Success, Failed or Cancelled): removes the files of the ephemeral versions its release selects, unless another deployment
    /// of a release selecting the same version is still running. Returns how many files were released.
    /// </summary>
    Task<int> ReleaseAfterDeploymentAsync(int deploymentId, CancellationToken ct);

    /// <summary>The daily backstop: removes the files of ephemeral versions no running deployment uses that were pushed longer ago than the grace period.</summary>
    Task<int> ReleaseUnusedAsync(CancellationToken ct);
}

public sealed class BuiltInEphemeralPackageService(IRepository repository, IBuiltInBlobRemover blobs, IEventService events, IUnitOfWork unitOfWork, BuiltInFeedSetting setting, TimeProvider time = null) : IBuiltInEphemeralPackageService
{
    // Publishing commits the release first and makes its deployment right after. For so long a release without one is taken to be in between.
    private static readonly TimeSpan DeploymentFollowsWithin = TimeSpan.FromMinutes(10);

    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    // Only the versions the deployment could have used: the acquisition fetches a built-in package by the selection's reference name, so a selection whose name is
    // not the package's id (a variable, an empty name) delivered no built-in package at all. The wider ReleaseSelectionSql predicate counts such a selection as using
    // every package of its version, which is right for keeping files and wrong for removing them: it would take the file of another package that shares the version
    // and still waits for its own first deployment. The running check below keeps the wide predicate.
    public async Task<int> ReleaseAfterDeploymentAsync(int deploymentId, CancellationToken ct)
    {
        const string scope = "EXISTS (SELECT 1 FROM release_selected_package r JOIN deployment d ON d.release_id = r.release_id WHERE d.id = {0} AND r.feed_id = b.feed_id AND r.version = b.version AND lower(r.package_reference_name) = lower(b.package_id))";

        return await ReleaseAsync(scope, deploymentId, ct).ConfigureAwait(false);
    }

    public async Task<int> ReleaseUnusedAsync(CancellationToken ct)
    {
        return await ReleaseAsync("b.published_date < {0}", Now - setting.EphemeralUnusedGrace, ct).ConfigureAwait(false);
    }

    private async Task<int> ReleaseAsync(string scope, object scopeValue, CancellationToken ct)
    {
        var ids = await MarkReleasedAsync(scope, scopeValue, ct).ConfigureAwait(false);

        if (ids.Count == 0) return 0;

        var released = await repository.QueryNoTracking<BuiltInPackage>(p => ids.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);

        foreach (var package in released)
            await FinishReleaseAsync(package, ct).ConfigureAwait(false);

        return released.Count;
    }

    // Two statements of one transaction. The first takes the rows and skips those a release that is being made holds (IBuiltInPackageVersionLock); the next run, or the daily backstop, looks at them again. The second is
    // sent when the rows are taken, so it sees every release that was committed before, and no other one can come while it looks. In one statement it would go on with what it saw before it came to the row.
    private async Task<List<int>> MarkReleasedAsync(string scope, object scopeValue, CancellationToken ct)
    {
        await using var transaction = repository.Database.CurrentTransaction == null ? await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;

        var taken = await TakeAsync(scope, scopeValue, ct).ConfigureAwait(false);
        var released = taken.Count == 0 ? taken : await MarkUnusedAsync(taken, ct).ConfigureAwait(false);

        if (transaction != null) await transaction.CommitAsync(ct).ConfigureAwait(false);

        return released;
    }

    private Task<List<int>> TakeAsync(string scope, object scopeValue, CancellationToken ct)
    {
        return repository.Database.SqlQueryRaw<int>($$"""
            SELECT b.id AS "Value" FROM builtin_package b WHERE b.delete_after_deploy AND b.blob_deleted_date IS NULL AND {{scope}} FOR UPDATE SKIP LOCKED
            """, scopeValue).ToListAsync(ct);
    }

    // Two deployments of one release that end at the same moment release the file exactly once, when the last of them has ended. A deployment whose task is missing is still being created and counts
    // as running, and so does a new release that has no deployment yet. The row is the only thing written: blob_deleted_date marks the file as removed.
    private Task<List<int>> MarkUnusedAsync(List<int> taken, CancellationToken ct)
    {
        var running = $$"""
            EXISTS (SELECT 1 FROM release_selected_package r2 JOIN deployment d2 ON d2.release_id = r2.release_id LEFT JOIN server_task t ON t.id = d2.task_id
                    WHERE {{ReleaseSelectionSql.Matches("r2", "b.feed_id", "b.package_id", "b.version")}}
                      AND (t.id IS NULL OR t.state NOT IN ({1}, {2}, {3}, {4})))
            """;

        var aboutToBeDeployed = $$"""
            EXISTS (SELECT 1 FROM release_selected_package r3 JOIN release l ON l.id = r3.release_id
                    WHERE {{ReleaseSelectionSql.Matches("r3", "b.feed_id", "b.package_id", "b.version")}}
                      AND l.created_date > {6} AND NOT EXISTS (SELECT 1 FROM deployment d3 WHERE d3.release_id = l.id))
            """;

        return repository.Database.SqlQueryRaw<int>($$"""
            UPDATE builtin_package b SET blob_deleted_date = {0}
            WHERE b.id = ANY({5}) AND NOT {{running}} AND NOT {{aboutToBeDeployed}}
            RETURNING b.id AS "Value"
            """, Now, TaskState.Success, TaskState.Failed, TaskState.Cancelled, TaskState.TimedOut, taken.ToArray(), Now - DeploymentFollowsWithin).ToListAsync(ct);
    }

    private async Task FinishReleaseAsync(BuiltInPackage package, CancellationToken ct)
    {
        await RecordReleaseAsync(package, ct).ConfigureAwait(false);
        await blobs.RemoveIfUnreferencedAsync(package, ct).ConfigureAwait(false);

        Log.Information("[BuiltInFeed] Removed the file of ephemeral version {Version} of {PackageId} after its deployments ended; the version and its releases stay", package.Version, package.PackageId);
    }

    // The row is changed with raw SQL, which the document audit of SaveChanges never sees, so the change is recorded here. A failure to audit never undoes it.
    private async Task RecordReleaseAsync(BuiltInPackage package, CancellationToken ct)
    {
        try
        {
            await events.RecordAsync(BuildEvent(package), ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Could not record the removal of the file of version {Version} of built-in package {PackageId}", package.Version, package.PackageId);
        }
    }

    private static RecordEventRequest BuildEvent(BuiltInPackage package)
    {
        return new RecordEventRequest
        {
            Category = EventCategory.DocumentModified,
            SpaceId = package.SpaceId,
            References = new DocumentEventReferences { DocumentType = "BuiltInPackage", Name = $"{package.PackageId} {package.Version} (file removed after deployment)" }
        };
    }
}
