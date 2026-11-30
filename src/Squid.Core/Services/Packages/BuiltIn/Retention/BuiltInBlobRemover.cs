using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.Storage;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>Removes a version's stored file once no stored version points at it any more. Used when a version is deleted and when an ephemeral version's file goes.</summary>
public interface IBuiltInBlobRemover : IScopedDependency
{
    /// <summary>Never throws for the store: a file that cannot be removed now is only wasted space, and is logged.</summary>
    Task RemoveIfUnreferencedAsync(BuiltInPackage package, CancellationToken ct);
}

public sealed class BuiltInBlobRemover(IBuiltInPackageRemover remover, IPackageBlobStoreRegistry registry, IBuiltInBlobLock blobLock) : IBuiltInBlobRemover
{
    // The caller has already removed or released its own row; failing for the file would leave a person looking at a version that no longer exists. Under the file's
    // lock, the one a push reusing the file takes around its check and its row insert: whichever comes second sees the other's outcome, so the file is never removed
    // from under a row that was just committed.
    public async Task RemoveIfUnreferencedAsync(BuiltInPackage package, CancellationToken ct)
    {
        try
        {
            await blobLock.RunAsync(package.StoreId, package.BlobKey, () => RemoveWhenNothingReferencesItAsync(package, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Could not remove file {BlobKey} of version {Version} of built-in package {PackageId} from store {StoreId}", package.BlobKey, package.Version, package.PackageId, package.StoreId);
        }
    }

    private async Task RemoveWhenNothingReferencesItAsync(BuiltInPackage package, CancellationToken ct)
    {
        if (await remover.IsBlobReferencedAsync(package.StoreId, package.BlobKey, ct).ConfigureAwait(false)) return;

        var store = await registry.ResolveAsync(package.StoreId, ct).ConfigureAwait(false);

        await store.DeleteAsync(package.BlobKey, ct).ConfigureAwait(false);
    }
}
