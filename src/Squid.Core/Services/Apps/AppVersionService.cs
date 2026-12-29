using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppVersionService : IScopedDependency
{
    /// <summary>Stores a new version of the app's own package, as any push does. Refused before a byte is read when the package is not the app's alone.</summary>
    Task<PushBuiltInPackageResponseData> PushAsync(PushAppVersionCommand command, CancellationToken ct);

    /// <summary>Stores what was fetched from a repository, with where it came from: as a version of the app's own package, or for a new app of a package that is no app yet. The commit counts for the version rule.</summary>
    Task<PushBuiltInPackageResponseData> StoreSourceAsync(StoreAppSourceCommand command, CancellationToken ct);

    /// <summary>A one-time URL to upload a new version of the app's own package with; refused as the upload itself would be.</summary>
    Task<PackageUploadTicketDto> PrepareUploadAsync(CreateAppUploadTicketCommand command, CancellationToken ct);

    /// <summary>Stores what was sent to such a URL. Whether the package is still the app's alone is asked again.</summary>
    Task<PushBuiltInPackageResponseData> UploadWithTicketAsync(UploadAppVersionWithTicketCommand command, CancellationToken ct);

    /// <summary>Takes back the version the caller has just uploaded, so one that could not be published does not stay behind.</summary>
    Task<DeleteBuiltInPackageVersionResponseData> DeleteAsync(DeleteAppVersionCommand command, CancellationToken ct);
}

public sealed class AppVersionService(IAppPlacementDataProvider apps, IAppPackageGuard guard, IAppSourcePackages sources, IBuiltInPackagePushService packages, IPackageUploadTicketIssuer tickets, ITicketedPackageUploader uploads, IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider stored, IBuiltInPackageUsage usage, IBuiltInPackageDeletionService deletion, ICurrentUser currentUser, TimeProvider time = null) : IAppVersionService
{
    public static readonly TimeSpan JustUploaded = TimeSpan.FromHours(1);

    public async Task<PushBuiltInPackageResponseData> PushAsync(PushAppVersionCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId, command.ProjectId, ct).ConfigureAwait(false);
        var packageId = await guard.GetExclusivePackageAsync(app, ct).ConfigureAwait(false);

        return await packages.PushAppVersionAsync(BuildPush(command, app, packageId), ct).ConfigureAwait(false);
    }

    public async Task<PushBuiltInPackageResponseData> StoreSourceAsync(StoreAppSourceCommand command, CancellationToken ct)
    {
        var packageId = await FindPackageOfSourceAsync(command, ct).ConfigureAwait(false);
        var push = new PushBuiltInPackageCommand { SpaceId = command.SpaceId.GetValueOrDefault(), PackageId = packageId, FileName = "source.zip", GitSha = command.Origin.Commit, DeclaredSizeBytes = command.SizeBytes, Content = command.Content };

        return await packages.PushSourceAsync(push, command.Origin, throughApp: command.ProjectId != null, ct).ConfigureAwait(false);
    }

    private async Task<string> FindPackageOfSourceAsync(StoreAppSourceCommand command, CancellationToken ct)
    {
        if (command.ProjectId is { } projectId) return await guard.GetExclusivePackageAsync(await FindAppAsync(command.SpaceId, projectId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        await guard.EnsureIsNoAppAsync(command.SpaceId.GetValueOrDefault(), command.PackageId, ct).ConfigureAwait(false);

        if (command.PackageNamedBySquid) await sources.EnsureHoldsOnlyAsync(command.SpaceId.GetValueOrDefault(), command.PackageId, command.Origin, ct).ConfigureAwait(false);

        return command.PackageId;
    }

    public async Task<PackageUploadTicketDto> PrepareUploadAsync(CreateAppUploadTicketCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId, command.ProjectId, ct).ConfigureAwait(false);
        var packageId = await guard.GetExclusivePackageAsync(app, ct).ConfigureAwait(false);
        var ticket = new CreatePackageUploadTicketCommand { SpaceId = app.SpaceId, PackageId = packageId, Version = command.Version, SizeBytes = command.SizeBytes, Sha256 = command.Sha256, Mode = command.Mode };

        return await tickets.IssueForAppAsync(ticket, app.Id, ct).ConfigureAwait(false);
    }

    public Task<PushBuiltInPackageResponseData> UploadWithTicketAsync(UploadAppVersionWithTicketCommand command, CancellationToken ct)
    {
        async Task<string> FindPackageAsync(CancellationToken token) => await guard.GetExclusivePackageAsync(await FindAppAsync(command.SpaceId, command.ProjectId, token).ConfigureAwait(false), token).ConfigureAwait(false);

        return uploads.UploadForAppAsync(command, FindPackageAsync, ct);
    }

    public async Task<DeleteBuiltInPackageVersionResponseData> DeleteAsync(DeleteAppVersionCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId, command.ProjectId, ct).ConfigureAwait(false);
        var packageId = await guard.GetOwnPackageAsync(app, ct).ConfigureAwait(false);
        var feed = await feeds.GetAsync(app.SpaceId, ct).ConfigureAwait(false);
        var version = command.Version ?? string.Empty;
        var package = await stored.GetAsync(feed.Id, packageId, version, ct).ConfigureAwait(false) ?? throw new BuiltInPackageNotFoundException(feed.Id, packageId, version);

        if (!await deletion.TryDeleteAppVersionAsync(package, currentUser.Id.GetValueOrDefault(), Now() - JustUploaded, ct).ConfigureAwait(false))
            throw await DescribeRefusalAsync(app, package, ct).ConfigureAwait(false);

        return new DeleteBuiltInPackageVersionResponseData { Deleted = true };
    }

    private async Task<ProjectEntity> FindAppAsync(int? spaceId, int projectId, CancellationToken ct)
    {
        return await apps.FindAppAsync(spaceId.GetValueOrDefault(), projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);
    }

    private static PushBuiltInPackageCommand BuildPush(PushAppVersionCommand command, ProjectEntity app, string packageId)
    {
        return new PushBuiltInPackageCommand
        {
            SpaceId = app.SpaceId,
            PackageId = packageId,
            Version = command.Version,
            FileName = command.FileName,
            GitSha = command.GitSha,
            DeclaredSizeBytes = command.DeclaredSizeBytes,
            Content = command.Content
        };
    }

    private async Task<Exception> DescribeRefusalAsync(ProjectEntity app, Persistence.Entities.Deployments.BuiltInPackage package, CancellationToken ct)
    {
        return await usage.IsVersionSelectedByReleaseAsync(package.FeedId, package.PackageId, package.Version, ct).ConfigureAwait(false)
            ? new PackageVersionInUseException(package.PackageId, package.Version)
            : new AppVersionNotDeletableException(app.Name, package.Version);
    }

    private DateTimeOffset Now() => (time ?? TimeProvider.System).GetUtcNow();
}
