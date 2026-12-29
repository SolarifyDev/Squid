using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Packages.Storage;

namespace Squid.Core.Services.DeploymentExecution.Packages.Sources.BuiltIn;

/// <summary>The deployment scripts of a version that was stored before Squid noted them when a package arrives: read from its archive, on the server's own disk and gone afterwards.</summary>
public interface IStoredPackageScripts : IScopedDependency
{
    Task<IReadOnlyList<string>> FindAsync(BuiltInPackage package, CancellationToken ct);
}

public sealed class StoredPackageScripts(IPackageBlobStoreRegistry registry) : IStoredPackageScripts
{
    public const string FolderName = "squid-builtin-scripts";

    public async Task<IReadOnlyList<string>> FindAsync(BuiltInPackage package, CancellationToken ct)
    {
        var path = Path.Combine(ServerPrivateDirectory.Resolve(FolderName), $"{Guid.NewGuid():N}{package.FileExtension}");

        try
        {
            await CopyAsync(package, path, ct).ConfigureAwait(false);

            // One that cannot be read now could be read when it was pushed; the deployment asks the agent in that case.
            return PackageScripts.FindIn(path) ?? [];
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task CopyAsync(BuiltInPackage package, string path, CancellationToken ct)
    {
        var store = await registry.ResolveAsync(package.StoreId, ct).ConfigureAwait(false);
        await using var blob = new VerifyingReadStream(await store.OpenReadAsync(package.BlobKey, ct).ConfigureAwait(false), package.PackageId, package.Version, package.SizeBytes, package.Sha256);
        await using var file = new FileStream(path, FileMode.CreateNew);

        await blob.CopyToAsync(file, ct).ConfigureAwait(false);
    }
}
