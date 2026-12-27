using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppVersionService : IScopedDependency
{
    /// <summary>Stores a new version of the app's own package, as any push does. Refused before a byte is read when the package is not the app's alone.</summary>
    Task<PushBuiltInPackageResponseData> PushAsync(PushAppVersionCommand command, CancellationToken ct);

    /// <summary>Takes back the version the caller has just uploaded, so one that could not be published does not stay behind.</summary>
    Task<DeleteBuiltInPackageVersionResponseData> DeleteAsync(DeleteAppVersionCommand command, CancellationToken ct);
}

public sealed class AppVersionService(IAppPlacementDataProvider apps, IAppPackageGuard guard, IBuiltInPackagePushService packages, IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider stored, IBuiltInPackageUsage usage, IBuiltInPackageDeletionService deletion, ICurrentUser currentUser, TimeProvider time = null) : IAppVersionService
{
    public static readonly TimeSpan JustUploaded = TimeSpan.FromHours(1);

    public async Task<PushBuiltInPackageResponseData> PushAsync(PushAppVersionCommand command, CancellationToken ct)
    {
        var app = await FindAppAsync(command.SpaceId, command.ProjectId, ct).ConfigureAwait(false);
        var packageId = await guard.GetExclusivePackageAsync(app, ct).ConfigureAwait(false);

        return await packages.PushAppVersionAsync(BuildPush(command, app, packageId), ct).ConfigureAwait(false);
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
