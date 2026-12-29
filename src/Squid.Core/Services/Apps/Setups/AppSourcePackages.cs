using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Git;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Message.Models.BuiltInPackages;
using BuiltInPackageEntity = Squid.Core.Persistence.Entities.Deployments.BuiltInPackage;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>
/// The package a new app from a repository gets when nobody named one. Nobody chose it, so it must never be somebody else's: a project that deploys such a package could take the version stored in it for its next release.
/// When in doubt it is a new name.
/// </summary>
public interface IAppSourcePackages : IScopedDependency
{
    /// <summary>
    /// The first of <c>name</c>, <c>name-2</c>, <c>name-3</c>… that is free, or whose newest version came from this very address, so that starting again makes no second package. Throws <see cref="AppAlreadyExistsException"/>
    /// when that one is an app already.
    /// </summary>
    Task<string> FindAsync(int spaceId, string name, string sourceAddress, CancellationToken ct);

    /// <summary>Asked again once it is known which folder was fetched: throws <see cref="AppSourcePackageTakenException"/> when the package has got a newest version from anywhere else since the start.</summary>
    Task EnsureHoldsOnlyAsync(int spaceId, string packageId, PackageOrigin origin, CancellationToken ct);
}

public sealed class AppSourcePackages(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IPublishedProjectDataProvider publishedProjects, IAppPackageGuard guard, IAppSetupDataProvider runs) : IAppSourcePackages
{
    public async Task<string> FindAsync(int spaceId, string name, string sourceAddress, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);
        var newest = (await packages.ListNewestAsync(feed.Id, name, ct).ConfigureAwait(false)).ToDictionary(p => p.PackageId, StringComparer.OrdinalIgnoreCase);

        for (var number = 1; ; number++)
        {
            var candidate = Numbered(name, number);

            if (newest.TryGetValue(candidate, out var version))
            {
                if (!CameFrom(version, sourceAddress)) continue;

                await guard.EnsureIsNoAppAsync(spaceId, candidate, ct).ConfigureAwait(false);

                return candidate;
            }

            if (await IsFreeAsync(spaceId, candidate, sourceAddress, ct).ConfigureAwait(false)) return candidate;
        }
    }

    public async Task EnsureHoldsOnlyAsync(int spaceId, string packageId, PackageOrigin origin, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);
        var newest = (await packages.ListNewestAsync(feed.Id, packageId, ct).ConfigureAwait(false)).SingleOrDefault(p => string.Equals(p.PackageId, packageId, StringComparison.OrdinalIgnoreCase));

        if (newest == null) return;

        if (OriginOf(newest) is not { } there || !IsSameRepository(there.Repository, origin.Repository) || FolderOf(there) != FolderOf(origin))
            throw new AppSourcePackageTakenException(packageId);
    }

    // A package without a version yet may still be an app's, or be about to get one from a run. A run from this address is the same publish, which is refused as one under way.
    private async Task<bool> IsFreeAsync(int spaceId, string packageId, string sourceAddress, CancellationToken ct)
    {
        if (await publishedProjects.FindByPackageAsync(spaceId, packageId, ct).ConfigureAwait(false) != null) return false;

        var open = await runs.FindOpenAsync(spaceId, packageId, ct).ConfigureAwait(false);

        return open == null || AppSetupSources.Read(open.Run.Source)?.Address == GitAddress.Clean(sourceAddress);
    }

    /// <summary>
    /// Before anything is fetched only the address is known, and not which part of what follows <c>/tree/</c> is the branch. So the whole of it is compared with the branch and folder the version came from; an address
    /// without it is the root of the repository. The same folder of another branch counts as another source.
    /// </summary>
    private static bool CameFrom(BuiltInPackageEntity version, string sourceAddress)
    {
        if (OriginOf(version) is not { } origin || !GitAddress.TryRead(sourceAddress, out var address) || !IsSameRepository(origin.Repository, address.Url)) return false;

        return address.Path == null ? FolderOf(origin).Length == 0 : address.Path == string.Join('/', new[] { origin.Reference, FolderOf(origin) }.Where(part => !string.IsNullOrEmpty(part)));
    }

    private static PackageOrigin OriginOf(BuiltInPackageEntity version) => PackageOrigins.Read(version.Origin, version.Sha256) is { Kind: PackageOriginKinds.Git } origin ? origin : null;

    private static string FolderOf(PackageOrigin origin) => origin.Folder ?? string.Empty;

    // GitLab asks for the name with ".git", so the same repository is stored with it and typed without.
    private static bool IsSameRepository(string one, string other) => one != null && other != null && WithoutSuffix(one) == WithoutSuffix(other);

    private static string WithoutSuffix(string url) => url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;

    private static string Numbered(string name, int number)
    {
        if (number == 1) return name;

        var suffix = $"-{number}";

        return name[..Math.Min(name.Length, BuiltInPackageIds.MaxLength - suffix.Length)].TrimEnd('.', '_', '-') + suffix;
    }
}
