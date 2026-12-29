using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Publishing;
using Squid.Message.Constants;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>Everything the index row of a push is made of.</summary>
internal sealed record PackageRecording(ExternalFeed Feed, string PackageId, string Version, StagedUpload Staged, BuiltInPackageFormat Format, string ContentFingerprint, StoredBlob Blob, string Source, BuiltInPackage Replacing, PackageFacts Facts, bool DeleteAfterDeploy, PackageOrigin Origin, FoundPublicValues PublicValues);

/// <summary>Decides whether a push may write its version, and writes the index row.</summary>
internal interface IBuiltInPackageRecorder : IScopedDependency
{
    /// <summary>
    /// Null when the version is new, the existing row when it may be replaced or restored. Throws <c>PackageVersionAlreadyExistsException</c> when it exists and <paramref name="replace"/> is not set,
    /// and <c>PackageVersionInUseException</c> when it is set but a release selects the version: a release is a promise that its version's bytes stay as they were.
    /// A version whose file was removed after its deployments is restored, releases or not, when the push holds the same content (see <see cref="BuiltInPackageRecorder.Restores"/>).
    /// </summary>
    Task<BuiltInPackage> EnsureWritableAsync(int feedId, string packageId, string version, bool replace, string contentFingerprint, CancellationToken ct);

    Task<BuiltInPackage> RecordAsync(PackageRecording recording, CancellationToken ct);

    /// <summary>
    /// Keeps what a new upload of the files a version already holds tells about them, when the version was stored by a Squid that knew less. Whoever is asked to upload a version
    /// again gets the same version back, so without this nothing would ever change.
    /// </summary>
    Task LearnAsync(BuiltInPackage existing, PackageFacts facts, FoundPublicValues publicValues, CancellationToken ct);
}

internal sealed class BuiltInPackageRecorder(IBuiltInPackageDataProvider packages, IBuiltInPackageUsage usage, ICurrentUser currentUser, IPublicValueHasher hasher, TimeProvider time = null) : IBuiltInPackageRecorder
{
    /// <summary>The recorded source of a version that was uploaded through its app. Not one of the sources a push may name.</summary>
    public const string AppSource = "app";

    /// <summary>The recorded source of a version that a run made of another one, with the same file. Nobody sent anything new, so nothing that waits for new versions may start for it.</summary>
    public const string CopySource = "copy";

    /// <summary>
    /// True when a push writes back the file of a version that was removed after its deployments: the same files (the content fingerprint), so every release that
    /// selects the version gets exactly what it recorded. A row without a fingerprint never matches.
    /// </summary>
    public static bool Restores(BuiltInPackage existing, string contentFingerprint)
    {
        return existing?.BlobDeletedDate != null && existing.ContentFingerprint != null && existing.ContentFingerprint == contentFingerprint;
    }

    public async Task<BuiltInPackage> EnsureWritableAsync(int feedId, string packageId, string version, bool replace, string contentFingerprint, CancellationToken ct)
    {
        var existing = await packages.GetAsync(feedId, packageId, version, ct).ConfigureAwait(false);

        if (existing == null || Restores(existing, contentFingerprint)) return existing;

        if (!replace)
            throw new PackageVersionAlreadyExistsException(packageId, version);

        // An early answer, so a push that cannot succeed fails before it writes a file. The row update checks again, atomically, because a release can select the
        // version while a long file write is going on.
        if (await usage.IsVersionSelectedByReleaseAsync(feedId, packageId, version, ct).ConfigureAwait(false))
            throw new PackageVersionInUseException(packageId, version);

        return existing;
    }

    public async Task<BuiltInPackage> RecordAsync(PackageRecording recording, CancellationToken ct)
    {
        var row = BuildRow(recording);

        if (recording.Replacing == null)
        {
            await packages.InsertAsync(row, ct).ConfigureAwait(false);

            return row;
        }

        row.Id = recording.Replacing.Id;

        if (Restores(recording.Replacing, recording.ContentFingerprint))
            await packages.RestoreContentAsync(row.Id, row, ct).ConfigureAwait(false);
        else
            await packages.ReplaceContentAsync(row.Id, row, ct).ConfigureAwait(false);

        return row;
    }

    public async Task LearnAsync(BuiltInPackage existing, PackageFacts facts, FoundPublicValues publicValues, CancellationToken ct)
    {
        var record = PublicValuesOf(publicValues, existing.SpaceId, existing.PackageId, existing.Sha256);

        if (record == null || PublicValueRecord.Read(existing)?.IsCurrent(hasher) == true) return;

        existing.Facts = PackageFactsJson.Serialize(facts);
        existing.PublicValues = record;

        await packages.LearnAsync(existing, ct).ConfigureAwait(false);
    }

    // Null when it cannot be told: the upload goes on, and publishing asks for it again.
    private string PublicValuesOf(FoundPublicValues found, int spaceId, string packageId, string sha256)
    {
        if (found == null) return null;

        try
        {
            return PublicValueRecord.Of(found, spaceId, packageId, sha256, hasher).Serialize();
        }
        catch (Exception ex)
        {
            Log.Warning("The public values of package {PackageId} could not be kept ({Error}); the upload goes on without them", packageId, ex.GetType().Name);

            return null;
        }
    }

    private BuiltInPackage BuildRow(PackageRecording r)
    {
        return new BuiltInPackage
        {
            SpaceId = r.Feed.SpaceId,
            FeedId = r.Feed.Id,
            PackageId = r.PackageId,
            Version = r.Version,
            FileExtension = BuiltInPackageFormats.ExtensionOf(r.Format),
            SizeBytes = r.Staged.SizeBytes,
            Sha256 = r.Staged.Sha256,
            ContentFingerprint = r.ContentFingerprint,
            StoreId = r.Blob.StoreId,
            BlobKey = r.Blob.Key,
            PublishedDate = (time ?? TimeProvider.System).GetUtcNow(),
            PublishedBy = currentUser?.Id ?? CurrentUsers.InternalUser.Id,
            Source = r.Source,
            Facts = PackageFactsJson.Serialize(r.Facts),
            PublicValues = PublicValuesOf(r.PublicValues, r.Feed.SpaceId, r.PackageId, r.Staged.Sha256),
            Origin = PackageOrigins.Serialize(r.Origin),
            DeleteAfterDeploy = r.DeleteAfterDeploy
        };
    }
}
