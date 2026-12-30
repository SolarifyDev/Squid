using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Packages.Sources.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.Reading;

/// <summary>
/// One stored version, named by what it holds as well: a version can be uploaded again. <see cref="Files"/> are paths in the package, or patterns as <c>PackageFilePattern</c> has them (<c>*/Dockerfile</c>, <c>*.json</c>), the most
/// important first, since the limits cut off at the end.
/// </summary>
public sealed record PackageTextRequest(int FeedId, string PackageId, string Version, string Sha256, IReadOnlyList<string> Files);

/// <summary>
/// The only way for file text of a package to get to a model. Files that may hold a secret are never opened, and what looks like a secret in the others is hidden (<c>SecretRedactor</c>). It does not ask who is calling:
/// the caller has to have checked that the person may see the package.
/// </summary>
public interface IPackageTextReader : IScopedDependency
{
    /// <summary>Throws <c>BuiltInPackageNotFoundException</c>, <c>BuiltInPackageNoLongerStoredException</c>, <c>PackageContentChangedException</c>, <c>PackageTooLargeException</c>, <c>PackageArchiveLimitExceededException</c>, <c>PackageArchiveRejectedException</c> or <c>PackageReadingTimedOutException</c>.</summary>
    Task<PackageTexts> ReadAsync(PackageTextRequest request, CancellationToken ct);
}

public sealed class PackageTextReader(IBuiltInPackageDataProvider packages, IPackageBlobStoreRegistry registry, PackageReadingSetting setting) : IPackageTextReader
{
    public async Task<PackageTexts> ReadAsync(PackageTextRequest request, CancellationToken ct)
    {
        var package = await LoadAsync(request, ct).ConfigureAwait(false);

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);

        limited.CancelAfter(setting.MaxTime);

        try
        {
            return await ReadStoredAsync(package, request.Files, limited.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PackageReadingTimedOutException(package.PackageId, package.Version, setting.MaxTime);
        }
    }

    private async Task<BuiltInPackage> LoadAsync(PackageTextRequest request, CancellationToken ct)
    {
        var package = await packages.GetAsync(request.FeedId, request.PackageId, request.Version, ct).ConfigureAwait(false) ?? throw new BuiltInPackageNotFoundException(request.FeedId, request.PackageId, request.Version);

        if (!string.Equals(package.Sha256, request.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new PackageContentChangedException(package.PackageId, package.Version);

        if (package.BlobDeletedDate != null)
            throw new BuiltInPackageNoLongerStoredException(package.PackageId, package.Version);

        return package;
    }

    private async Task<PackageTexts> ReadStoredAsync(BuiltInPackage package, IReadOnlyList<string> files, CancellationToken ct)
    {
        var copy = await CopyAsync(package, ct).ConfigureAwait(false);

        try
        {
            return new PackageTextArchive(copy.Path, setting, ct).Read(files);
        }
        finally
        {
            File.Delete(copy.Path);
        }
    }

    // A zip is read from its end, which a store cannot do. The copy is compared with the recorded hash on the way.
    private async Task<StagedUpload> CopyAsync(BuiltInPackage package, CancellationToken ct)
    {
        var store = await registry.ResolveAsync(package.StoreId, ct).ConfigureAwait(false);

        await using var blob = new VerifyingReadStream(await store.OpenReadAsync(package.BlobKey, ct).ConfigureAwait(false), package.PackageId, package.Version, package.SizeBytes, package.Sha256);

        return await UploadStager.StageAsync(blob, setting.MaxPackageBytes, package.SizeBytes, ct).ConfigureAwait(false);
    }
}
