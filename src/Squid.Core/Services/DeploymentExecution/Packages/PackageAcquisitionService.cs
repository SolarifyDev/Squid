using System.Security.Cryptography;
using Squid.Core.DependencyInjection;
using Squid.Core.Services.Common;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Http;
using Squid.Core.Settings.Scripts;

namespace Squid.Core.Services.DeploymentExecution.Packages;

public class PackageAcquisitionService(IPackageContentFetcher packageContentFetcher, IEnumerable<IPackageFileStreamSource> fileStreamSources = null, RunScriptSetting runScriptSetting = null) : IPackageAcquisitionService
{
    public Task<PackageAcquisitionResult> AcquireAsync(ExternalFeed feed, string packageId, string version, int deploymentId, CancellationToken ct)
        => AcquireAsync(feed, packageId, version, deploymentId, scriptPackage: false, ct);

    public Task<PackageAcquisitionResult> AcquireScriptPackageAsync(ExternalFeed feed, string packageId, string version, int deploymentId, CancellationToken ct)
        => AcquireAsync(feed, packageId, version, deploymentId, scriptPackage: true, ct);

    private async Task<PackageAcquisitionResult> AcquireAsync(ExternalFeed feed, string packageId, string version, int deploymentId, bool scriptPackage, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            throw new InvalidOperationException("Package ID is required for package acquisition.");
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException($"Package version is required for package '{packageId}'.");
        if (feed is null)
            throw new InvalidOperationException($"Feed is required for package '{packageId}' v{version}.");

        var feedType = feed.FeedType ?? string.Empty;
        if (IsUnsupportedPackageFeed(feedType))
        {
            throw new InvalidOperationException(
                $"Feed type '{feed.FeedType}' cannot be installed by Deploy a Package. Use an archive-capable feed (NuGet/GitHub/HTTP).");
        }

        var streaming = fileStreamSources?.FirstOrDefault(s => s.CanHandle(feedType));

        if (streaming != null)
            return await AcquireStreamedAsync(streaming, feed, packageId, version, deploymentId, ct).ConfigureAwait(false);

        var fetchResult = scriptPackage
            ? await packageContentFetcher.FetchArchiveAsync(feed, packageId, version, ct).ConfigureAwait(false)
            : await packageContentFetcher.FetchAsync(feed, packageId, version, ct).ConfigureAwait(false);

        if (fetchResult.Warnings.Count > 0)
            Log.Warning("[Deploy] Package fetch warnings for {PackageId} v{Version}: {Warnings}", packageId, version, string.Join("; ", fetchResult.Warnings));

        if (fetchResult.RawBytes.Length == 0)
            throw new InvalidOperationException($"Package {packageId} v{version} from feed {feed.Id} returned empty content.");

        // Reject hostile archive entries before caching/uploading. BusyBox unzip rewrites
        // traversal names during listing, so remote shell guards alone are not sufficient.
        int? tarScanLimitMiB = scriptPackage ? runScriptSetting?.TarMaxScanMiB ?? RunScriptSetting.DefaultTarMaxScanMiB : null;
        PackageArchiveSafety.EnsureArchiveEntriesAreSafe(fetchResult.RawBytes, packageId, version, tarScanLimitMiB);

        // Content-address under the deployment dir so concurrent acquisitions of the same
        // package id/version (common in parallel E2E fixtures that each mint deploymentId=1)
        // cannot overwrite each other and trip SHA-256 verification on the agent.
        var hash = Convert.ToHexString(SHA256.HashData(fetchResult.RawBytes)).ToLowerInvariant();
        var storageDir = EnsureStorageDirectory(deploymentId, hash);

        var extension = fetchResult.FileExtension ?? ResolveArchiveExtension(feedType, packageId, feed.FeedUri);
        var safePackageId = PackageInstallationPath.EncodeExternalIdentitySegment(packageId, "Package");
        var safeVersion = PackageInstallationPath.EncodeExternalIdentitySegment(version, "Version");
        var localPath = Path.Combine(storageDir, $"{safePackageId}.{safeVersion}{extension}");
        ServerPrivateDirectory.EnsureNotLink(localPath);

        await File.WriteAllBytesAsync(localPath, fetchResult.RawBytes, ct).ConfigureAwait(false);

        Log.Information("[Deploy] Package acquired: {PackageId} v{Version} -> {LocalPath} ({SizeBytes} bytes, hash {Hash})", packageId, version, localPath, fetchResult.RawBytes.Length, hash);

        return new PackageAcquisitionResult(localPath, packageId, version, fetchResult.RawBytes.Length, hash);
    }

    // A feed that can stream its file is copied straight to disk. The source verifies what it reads against the hash and size recorded when the package was stored (the read
    // that reaches the end throws on a mismatch), which is what stands in for the archive checks the byte-array path runs: the package was checked when it was pushed.
    private static async Task<PackageAcquisitionResult> AcquireStreamedAsync(IPackageFileStreamSource source, ExternalFeed feed, string packageId, string version, int deploymentId, CancellationToken ct)
    {
        await using var opened = await source.OpenAsync(feed, packageId, version, ct).ConfigureAwait(false);

        var storageDir = EnsureStorageDirectory(deploymentId, opened.Sha256);
        var safePackageId = PackageInstallationPath.EncodeExternalIdentitySegment(packageId, "Package");
        var safeVersion = PackageInstallationPath.EncodeExternalIdentitySegment(version, "Version");
        var localPath = Path.Combine(storageDir, $"{safePackageId}.{safeVersion}{opened.FileExtension}");

        ServerPrivateDirectory.EnsureNotLink(localPath);

        await CopyOrDeleteAsync(opened.Content, localPath, ct).ConfigureAwait(false);

        Log.Information("[Deploy] Package acquired: {PackageId} v{Version} -> {LocalPath} ({SizeBytes} bytes, hash {Hash})", packageId, version, localPath, opened.SizeBytes, opened.Sha256);

        return new PackageAcquisitionResult(localPath, packageId, version, opened.SizeBytes, opened.Sha256);
    }

    // Each level is made (or validated) by this server and owner-only: a script running on the server cannot have created <deploymentId> or <hash> first, nor swapped one for a link.
    private static string EnsureStorageDirectory(int deploymentId, string hash)
        => ServerPrivateDirectory.EnsureTree(PackageAcquisitionServiceExtensions.BuildPackageStorageRoot(), deploymentId.ToString(), hash);

    private static async Task CopyOrDeleteAsync(Stream content, string localPath, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);

            await content.CopyToAsync(file, 81920, ct).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(localPath);

            throw;
        }
    }

    internal static bool IsUnsupportedPackageFeed(string feedType)
    {
        if (string.IsNullOrWhiteSpace(feedType))
            return false;

        return feedType.Contains("Docker", StringComparison.OrdinalIgnoreCase)
            || feedType.Contains("Helm", StringComparison.OrdinalIgnoreCase)
            || feedType.Contains("Container", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveArchiveExtension(string feedType, string packageId, string feedUri)
    {
        var fromPackageId = InferExtensionFromPath(packageId);
        if (fromPackageId != null)
            return fromPackageId;

        if (!string.IsNullOrWhiteSpace(feedType) && feedType.Contains("NuGet", StringComparison.OrdinalIgnoreCase))
            return ".nupkg";

        if (!string.IsNullOrWhiteSpace(feedType) && feedType.Contains("GitHub", StringComparison.OrdinalIgnoreCase))
            return ".tar.gz";

        // Only honor feedUri when the last path segment looks like a package file
        // (e.g. .../download/app.nupkg). Generic feed base URIs must not override.
        var fromUri = InferExtensionFromPackageFilePath(feedUri);
        if (fromUri != null)
            return fromUri;

        return ".zip";
    }

    private static string InferExtensionFromPath(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var path = value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            path = uri.AbsolutePath;

        if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            return path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? ".tgz" : ".tar.gz";

        if (path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
            return ".nupkg";

        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return ".zip";

        if (path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            return ".tar";

        return null;
    }

    private static string InferExtensionFromPackageFilePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var path = value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            path = uri.AbsolutePath;

        path = path.TrimEnd('/');
        var lastSlash = path.LastIndexOf('/');
        var fileName = lastSlash >= 0 ? path[(lastSlash + 1)..] : path;
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOf('.') < 0)
            return null;

        return InferExtensionFromPath(fileName);
    }

}
