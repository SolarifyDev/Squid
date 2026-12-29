using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>The only reader and writer of the built-in package index. Package ids are matched ignoring case everywhere here; versions are matched exactly.</summary>
public interface IBuiltInPackageDataProvider : IScopedDependency
{
    /// <summary>
    /// The casing of the package id the feed keeps: the first one ever pushed. Fixes <paramref name="packageId"/>'s casing as the canonical one when the feed has
    /// no such package yet; atomic, so two first pushes racing with different casings still agree on one.
    /// </summary>
    Task<string> ResolveCanonicalIdAsync(int feedId, string packageId, CancellationToken ct);

    Task<BuiltInPackage> GetAsync(int feedId, string packageId, string version, CancellationToken ct);

    Task<List<BuiltInPackage>> ListVersionsAsync(int feedId, string packageId, CancellationToken ct);

    /// <summary>The newest version of the package <paramref name="packageId"/> and of each whose id is that and a dash and more.</summary>
    Task<List<BuiltInPackage>> ListNewestAsync(int feedId, string packageId, CancellationToken ct);

    /// <summary>The packages whose id contains <paramref name="filter"/> (all when empty), ordered by id.</summary>
    Task<List<BuiltInPackageDto>> ListPackagesAsync(int feedId, string filter, int take, CancellationToken ct);

    /// <summary>Adds the version. Throws <c>PackageVersionAlreadyExistsException</c> when it exists, even when another push added it a moment ago.</summary>
    Task InsertAsync(BuiltInPackage package, CancellationToken ct);

    /// <summary>
    /// Overwrites what the stored version points at (its file, fingerprint and who published it when and how), keeping its id, package id and version. Atomic with a
    /// check that no release selects the version: throws <c>PackageVersionInUseException</c> and changes nothing when one does.
    /// </summary>
    Task ReplaceContentAsync(int id, BuiltInPackage content, CancellationToken ct);

    /// <summary>
    /// Writes back the file of a version that was removed after its deployments: points the row at the new file and clears <c>BlobDeletedDate</c>. Unlike a replace
    /// it is allowed while releases select the version, because the content fingerprint must equal the row's (part of the UPDATE): the releases get the same files.
    /// Throws <c>PackageVersionAlreadyExistsException</c> and changes nothing when the row is stored again already or holds other content.
    /// </summary>
    Task RestoreContentAsync(int id, BuiltInPackage content, CancellationToken ct);

    /// <summary>Stores the facts and the public values of the version anew. Changes nothing when the version holds another file by now.</summary>
    Task LearnAsync(BuiltInPackage package, CancellationToken ct);

    /// <summary>Makes an ephemeral version a kept one. False, changing nothing, when its file was removed first.</summary>
    Task<bool> KeepAsync(int id, CancellationToken ct);
}
