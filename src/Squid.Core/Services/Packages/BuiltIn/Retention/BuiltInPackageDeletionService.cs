using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>Deletes stored versions: by a person (refused while a release selects the version) and by retention (skips such a version).</summary>
public interface IBuiltInPackageDeletionService : IScopedDependency
{
    /// <summary>Throws <c>BuiltInPackageNotFoundException</c> when the version is not there and <c>PackageVersionInUseException</c> when a release selects it.</summary>
    Task DeleteVersionAsync(DeleteBuiltInPackageVersionCommand command, CancellationToken ct);

    /// <summary>False, deleting nothing, when the version is gone already or a release selects it.</summary>
    Task<bool> TryDeleteAsync(int id, CancellationToken ct);

    /// <summary>False, deleting nothing, unless the version was uploaded through its app by this person since then, is the newest of its package, and no release selects it.</summary>
    Task<bool> TryDeleteAppVersionAsync(BuiltInPackage package, int uploadedBy, DateTimeOffset since, CancellationToken ct);
}

public sealed class BuiltInPackageDeletionService(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IBuiltInPackageRemover remover, IBuiltInBlobRemover blobs, IEventService events, IUnitOfWork unitOfWork) : IBuiltInPackageDeletionService
{
    public async Task DeleteVersionAsync(DeleteBuiltInPackageVersionCommand command, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(command.SpaceId, ct).ConfigureAwait(false);
        var package = await packages.GetAsync(feed.Id, command.PackageId ?? string.Empty, command.Version ?? string.Empty, ct).ConfigureAwait(false);

        if (package == null)
            throw new BuiltInPackageNotFoundException(feed.Id, command.PackageId, command.Version);

        if (await DeleteRowAsync(package, ct).ConfigureAwait(false)) return;

        throw await DescribeRefusalAsync(feed.Id, package, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryDeleteAsync(int id, CancellationToken ct)
    {
        var package = await remover.FindAsync(id, ct).ConfigureAwait(false);

        return package != null && await DeleteRowAsync(package, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryDeleteAppVersionAsync(BuiltInPackage package, int uploadedBy, DateTimeOffset since, CancellationToken ct)
    {
        if (!await remover.DeleteAppVersionIfUnusedAsync(package.Id, uploadedBy, since, ct).ConfigureAwait(false)) return false;

        await FinishDeletionAsync(package, ct).ConfigureAwait(false);

        return true;
    }

    private async Task<bool> DeleteRowAsync(BuiltInPackage package, CancellationToken ct)
    {
        if (!await remover.DeleteIfUnusedAsync(package.Id, ct).ConfigureAwait(false)) return false;

        await FinishDeletionAsync(package, ct).ConfigureAwait(false);

        return true;
    }

    private async Task FinishDeletionAsync(BuiltInPackage package, CancellationToken ct)
    {
        await RecordDeletionAsync(package, ct).ConfigureAwait(false);
        await blobs.RemoveIfUnreferencedAsync(package, ct).ConfigureAwait(false);
    }

    // The delete found nothing to delete: either a release selects the version, or another call removed it first.
    private async Task<Exception> DescribeRefusalAsync(int feedId, BuiltInPackage package, CancellationToken ct)
    {
        var stillThere = await packages.GetAsync(feedId, package.PackageId, package.Version, ct).ConfigureAwait(false);

        return stillThere == null ? new BuiltInPackageNotFoundException(feedId, package.PackageId, package.Version) : new PackageVersionInUseException(package.PackageId, package.Version);
    }

    // The row is removed with raw SQL, which the document audit of SaveChanges never sees, so the deletion is recorded here. A failure to audit never undoes it.
    private async Task RecordDeletionAsync(BuiltInPackage package, CancellationToken ct)
    {
        try
        {
            await events.RecordAsync(BuildEvent(package), ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Could not record the deletion of version {Version} of built-in package {PackageId}", package.Version, package.PackageId);
        }
    }

    private static RecordEventRequest BuildEvent(BuiltInPackage package)
    {
        return new RecordEventRequest
        {
            Category = EventCategory.DocumentDeleted,
            SpaceId = package.SpaceId,
            References = new DocumentEventReferences { DocumentType = "BuiltInPackage", Name = $"{package.PackageId} {package.Version}" }
        };
    }
}
