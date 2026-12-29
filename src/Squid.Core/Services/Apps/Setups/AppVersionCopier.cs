using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Constants;
using BuiltInPackageEntity = Squid.Core.Persistence.Entities.Deployments.BuiltInPackage;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppVersionCopier : IScopedDependency
{
    /// <summary>
    /// Stores the version again under the next free name, pointing at the same file, and makes it the run's version: both or neither. Answers the new version; null when the claim no longer holds the run or the run has made its
    /// copy already. Throws <see cref="PackageVersionAlreadyExistsException"/> when somebody took the name at that moment.
    /// </summary>
    Task<string> CopyAsync(CopyAppVersionCommand command, CancellationToken ct);
}

public sealed class AppVersionCopier(IAppPlacementDataProvider apps, IAppPackageGuard guard, IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IReleaseDataProvider releases, IBuiltInBlobLock blobLock, IAppSetupStore runs, IRepository repository, ICurrentUser currentUser) : IAppVersionCopier
{
    public async Task<string> CopyAsync(CopyAppVersionCommand command, CancellationToken ct)
    {
        var app = await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", command.ProjectId);
        var packageId = await guard.GetExclusivePackageAsync(app, ct).ConfigureAwait(false);
        var feed = await feeds.GetAsync(app.SpaceId, ct).ConfigureAwait(false);
        var original = await packages.GetAsync(feed.Id, packageId, command.Version, ct).ConfigureAwait(false) ?? throw new BuiltInPackageNotFoundException(feed.Id, packageId, command.Version);

        string copied = null;

        // Whoever removes a file asks under this lock whether a version still needs it, so the file stays when the copy is there first, and the copy is refused when it is not.
        await blobLock.RunAsync(original.StoreId, original.BlobKey, async () =>
        {
            await EnsureStillHasItsFileAsync(original, command.PackageSha256 ?? original.Sha256, ct).ConfigureAwait(false);

            var version = BuiltInVersionCopies.NextFree(original.Version, original.Source == BuiltInPackageRecorder.CopySource, await TakenAsync(original, app.Id, ct).ConfigureAwait(false));

            if (!await runs.UseCopyAsync(Transaction(), command.RunId, command.Claim, version, ct).ConfigureAwait(false)) return;

            await packages.InsertAsync(CopyOf(original, version, currentUser.Id ?? CurrentUsers.InternalUser.Id), ct).ConfigureAwait(false);

            copied = version;
        }, ct).ConfigureAwait(false);

        return copied;
    }

    private async Task EnsureStillHasItsFileAsync(BuiltInPackageEntity original, string sha256, CancellationToken ct)
    {
        var now = await packages.GetAsync(original.FeedId, original.PackageId, original.Version, ct).ConfigureAwait(false) ?? throw new BuiltInPackageNotFoundException(original.FeedId, original.PackageId, original.Version);

        if (now.BlobDeletedDate != null)
            throw new BuiltInPackageNoLongerStoredException(original.PackageId, original.Version);

        if (now.BlobKey != original.BlobKey || now.StoreId != original.StoreId || !string.Equals(now.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
            throw new PublishPackageReplacedException(original.PackageId, original.Version);
    }

    // A release made by hand may have the name without any package having it. The copy would be published as that release, without the settings it is made for.
    private async Task<IEnumerable<string>> TakenAsync(BuiltInPackageEntity original, int projectId, CancellationToken ct)
    {
        var stored = await packages.ListVersionsAsync(original.FeedId, original.PackageId, ct).ConfigureAwait(false);
        var released = await releases.GetVersionsAsync(projectId, ct).ConfigureAwait(false);

        return stored.Select(p => p.Version).Concat(released);
    }

    private NpgsqlTransaction Transaction() => (NpgsqlTransaction)repository.Database.CurrentTransaction!.GetDbTransaction();

    /// <summary>The same file and all that is known of it. Only its name, and who made it when, are its own.</summary>
    internal static BuiltInPackageEntity CopyOf(BuiltInPackageEntity original, string version, int userId) => new()
    {
        SpaceId = original.SpaceId,
        FeedId = original.FeedId,
        PackageId = original.PackageId,
        Version = version,
        FileExtension = original.FileExtension,
        SizeBytes = original.SizeBytes,
        Sha256 = original.Sha256,
        ContentFingerprint = original.ContentFingerprint,
        StoreId = original.StoreId,
        BlobKey = original.BlobKey,
        PublishedDate = DateTimeOffset.UtcNow,
        PublishedBy = userId,
        Source = BuiltInPackageRecorder.CopySource,
        Facts = original.Facts,
        PublicValues = original.PublicValues,
        Origin = original.Origin,
        DeleteAfterDeploy = original.DeleteAfterDeploy
    };
}
