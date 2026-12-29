using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Settings.Apps;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Git;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps.Sources;

/// <summary>What publishing an app's repository would do now. It says that an access token is used, never which.</summary>
/// <param name="Repository">The repository, without the branch and folder.</param>
/// <param name="Reference">The branch or tag the commit was found by, or the commit itself.</param>
/// <param name="Folder">Null for the whole repository.</param>
public sealed record AppSourcePreview(int ProjectId, string AppName, string Repository, string Reference, string Folder, string Commit, bool UsesAccessToken, int? EnvironmentId, string EnvironmentName);

public interface IAppSourcePublisher : IScopedDependency
{
    /// <summary>
    /// Publishes the commit the command names of the app's own repository: fetches it, stores it as a version of the app's package and publishes that, each asking for its rights again. Throws
    /// <see cref="AppSourcePublishRefusedException"/> for what the caller or a person has to do first. When it is called again after an interruption, the same content is the same version, and one that is deployed already is
    /// answered instead of deployed twice.
    /// </summary>
    Task<PublishAppSourceResponseData> PublishAsync(PublishAppSourceCommand command, CancellationToken ct);

    /// <summary>Asks the repository which commit it is at. Refuses what publishing would refuse for the same reason; it neither downloads nor compares.</summary>
    Task<AppSourcePreview> PreviewAsync(PublishAppSourceCommand command, CancellationToken ct);

    /// <summary>Which address and which environment a plan of the command is for, without asking the repository.</summary>
    Task<string> StampAsync(PublishAppSourceCommand command, CancellationToken ct);
}

public sealed class AppSourcePublisher(IRepository repository, IAppPlacementDataProvider apps, IResourceScopeGuard scopeGuard, IServerTaskDataProvider tasks, IAppSourceReads reads, IAppSourceStore store, IAppSourceTokens tokens, IAppSourceService trace, IGitSourceLocator locator, IGitRemoteReader reader, IGitSnapshotWriter snapshots, IAppDeploymentStarter starter, IMediator mediator, ICurrentUser currentUser, AppSetupSetting setting) : IAppSourcePublisher
{
    private const string OnThePage = "on the app's page in Squid";

    private sealed record AppWithSource(ProjectEntity App, AppSource Source, AppSourcePlace Place, Deployment Last);

    private sealed record Fetched(GitLocation Location, GitSnapshot Snapshot);

    public async Task<PublishAppSourceResponseData> PublishAsync(PublishAppSourceCommand command, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(command.SeenCommit))
            throw new AppSourcePublishRefusedException(AppSourcePublishRefusedException.CommitNeeded, "Say which commit to publish. A preview of this operation names the one the repository is at.");

        var app = await LoadAsync(command, ct).ConfigureAwait(false);
        var directory = Directory.CreateTempSubdirectory("squid-source-").FullName;

        try
        {
            var zip = Path.Combine(directory, "source.zip");
            var fetched = await FetchAsync(app, command.SeenCommit, zip, ct).ConfigureAwait(false);
            var stored = await StoreAsync(app, fetched, zip, ct).ConfigureAwait(false);

            return await FindPublishedAsync(app, stored, fetched, ct).ConfigureAwait(false) ?? await PublishStoredAsync(app, stored, fetched, ct).ConfigureAwait(false);
        }
        finally
        {
            GitFetchedRepository.Delete(directory);
        }
    }

    public async Task<AppSourcePreview> PreviewAsync(PublishAppSourceCommand command, CancellationToken ct)
    {
        var app = await LoadAsync(command, ct).ConfigureAwait(false);

        var (location, revision) = await ReadAsync(app, setting.CheckSourceWithin, async (source, token) =>
        {
            var found = await locator.LocateAsync(source, token).ConfigureAwait(false);

            return (found, await reader.ResolveAsync(found.Source, token).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);

        var environmentId = app.Last?.EnvironmentId;
        var environment = await repository.QueryNoTracking<Persistence.Entities.Deployments.Environment>(e => e.Id == environmentId).Select(e => e.Name).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new AppSourcePreview(app.App.Id, app.App.Name, app.Place.Repository, revision.Reference, location.Folder, revision.Commit, app.Source.ProtectedAccessToken != null, environmentId, environment);
    }

    public async Task<string> StampAsync(PublishAppSourceCommand command, CancellationToken ct)
    {
        var source = await FindSourceAsync(command, ct).ConfigureAwait(false);
        var last = await apps.FindLastDeploymentAsync(command.ProjectId, ct).ConfigureAwait(false);

        return $"{source?.Address}|{last?.EnvironmentId}|{string.Join(',', DeploymentTargetFinder.ParseTargetSelection(last?.Json).SpecificMachineIds.Order())}";
    }

    // ── The app ───────────────────────────────────────────

    private async Task<AppWithSource> LoadAsync(PublishAppSourceCommand command, CancellationToken ct)
    {
        var app = await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", command.ProjectId);
        var source = await FindSourceAsync(command, ct).ConfigureAwait(false);

        // The token is for its own repository; an address of another one never gets it.
        if (AppSourcePlace.Of(source?.Address) is not { } place || place.Repository != source.Repository)
            throw new AppSourcePublishRefusedException(AppSourcePublishRefusedException.NoSource, $"{app.Name} was not published from a repository yet. A person publishes it from one first, {OnThePage}.");

        var last = await apps.FindLastDeploymentAsync(app.Id, ct).ConfigureAwait(false);

        // The command names the app and not where it runs. Publishing asks this too, but only after the repository was read and a version stored.
        await scopeGuard.EnsureAsync(app.SpaceId, [new ResourceScopeTarget(app.Id, app.ProjectGroupId, last?.EnvironmentId)], ct).ConfigureAwait(false);

        return new AppWithSource(app, source, place, last);
    }

    private Task<AppSource> FindSourceAsync(PublishAppSourceCommand command, CancellationToken ct) => repository.QueryNoTracking<AppSource>(s => s.ProjectId == command.ProjectId && s.SpaceId == command.SpaceId).FirstOrDefaultAsync(ct);

    // ── Reading the repository ────────────────────────────

    private async Task<Fetched> FetchAsync(AppWithSource app, string seenCommit, string zip, CancellationToken ct)
    {
        var fetched = await ReadAsync(app, setting.ReadSourceWithin, async (source, token) =>
        {
            var location = await locator.LocateAsync(source, token).ConfigureAwait(false);

            return new Fetched(location, await snapshots.WriteAsync(location, zip, token).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);

        EnsureSeen(seenCommit, fetched.Snapshot.Revision.Commit);

        if (fetched.Snapshot.FileCount == 0) throw Unusable(new AppSetupSourceEmptyException(fetched.Snapshot.LeftOut.Concat(fetched.Snapshot.LinksLeftOut).ToList()));

        return fetched;
    }

    private static void EnsureSeen(string seen, string now)
    {
        if (!string.Equals(seen, now, StringComparison.OrdinalIgnoreCase))
            throw new AppSourcePublishRefusedException(AppSourcePublishRefusedException.CommitMoved, $"The repository is at commit {now} now, not at {seen}. Nothing was published. To publish the new one, preview it and have it approved.");
    }

    private async Task<T> ReadAsync<T>(AppWithSource app, TimeSpan within, Func<GitSource, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        var source = new GitSource(app.Place.Address, Credential: ReadToken(app)) { PublicOnly = true };
        var readId = await BeginReadAsync(app, within, ct).ConfigureAwait(false);

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(within);

        try
        {
            var found = await read(source, limited.Token).ConfigureAwait(false);

            if (app.Source.AccessTokenRefusedDate != null) await store.MarkAcceptedAsync(app.Source.ProtectedAccessToken, ct).ConfigureAwait(false);

            return found;
        }
        catch (Exception ex) when (ex is OperationCanceledException or GitSourceException && !ct.IsCancellationRequested)
        {
            throw await RefusalOfAsync(app, ex, within, ct).ConfigureAwait(false);
        }
        finally
        {
            await reads.EndAsync(readId).ConfigureAwait(false);
        }
    }

    private GitCredential ReadToken(AppWithSource app)
    {
        try
        {
            return tokens.Read(app.Source.ProtectedAccessToken, app.Place.Repository);
        }
        catch (AppSourceAccessException ex)
        {
            throw NeedsPerson(ex.Code, "Squid can no longer read the access token it kept for this repository.");
        }
    }

    private async Task<int> BeginReadAsync(AppWithSource app, TimeSpan within, CancellationToken ct)
    {
        try
        {
            return await reads.BeginAsync(app.App.SpaceId, currentUser.Id.GetValueOrDefault(), within, ct).ConfigureAwait(false);
        }
        catch (AppSetupFetchLimitReachedException ex)
        {
            throw new AppSourcePublishRefusedException(AppSourcePublishRefusedException.TooManyReads, ex.Message);
        }
    }

    private async Task<AppSourcePublishRefusedException> RefusalOfAsync(AppWithSource app, Exception ex, TimeSpan within, CancellationToken ct)
    {
        if (ex is not GitSourceException { Kind: not GitSourceErrorKind.TimedOut } git)
            return new AppSourcePublishRefusedException(AppSourcePublishRefusedException.TookTooLong, $"The repository was not read within {within.TotalSeconds:0} seconds, so nothing was published. Try again, or a person publishes it {OnThePage}, where reading may take longer.");

        if (git.Kind is not (GitSourceErrorKind.RepositoryNotFoundOrPrivate or GitSourceErrorKind.CredentialRejected)) return Unusable(git);

        if (app.Source.ProtectedAccessToken == null) return NeedsPerson(AppSetupResultCodes.SourceNeedsToken, "Squid cannot read this repository: it does not exist any more, or it is private.");

        await store.MarkRefusedAsync(app.Source.ProtectedAccessToken, ct).ConfigureAwait(false);

        return NeedsPerson(AppSetupResultCodes.SourceTokenRefused, "The repository host did not accept the access token kept for this repository. It may have expired or been withdrawn, or it may not read this repository.");
    }

    private static AppSourcePublishRefusedException NeedsPerson(string code, string message) => new(code, $"{message} A person has to publish the app once with a valid access token, {OnThePage}. An AI agent cannot give one.");

    private static AppSourcePublishRefusedException Unusable(Exception ex) => new(AppSetupResultCodes.SourceUnusable, ex.Message);

    // ── Publishing ────────────────────────────────────────

    // Sent as messages, so the rights are asked again for the storing and for the publish, after the time the fetch took.
    private async Task<BuiltInPackageVersionDto> StoreAsync(AppWithSource app, Fetched fetched, string zip, CancellationToken ct)
    {
        await using var content = File.OpenRead(zip);

        var origin = PackageOriginOf(fetched);
        var command = new StoreAppSourceCommand { SpaceId = app.App.SpaceId, ProjectId = app.App.Id, Origin = origin, Content = content, SizeBytes = content.Length };

        return (await mediator.SendAsync<StoreAppSourceCommand, StoreAppSourceResponse>(command, ct).ConfigureAwait(false)).Data.Package;
    }

    private static PackageOrigin PackageOriginOf(Fetched fetched) => new() { Kind = PackageOriginKinds.Git, Repository = fetched.Snapshot.Revision.Url, Reference = fetched.Snapshot.Revision.Reference, Folder = fetched.Location.Folder, Commit = fetched.Snapshot.Revision.Commit };

    // The same request again, or one that was interrupted after it had made the deployment.
    private async Task<PublishAppSourceResponseData> FindPublishedAsync(AppWithSource app, BuiltInPackageVersionDto stored, Fetched fetched, CancellationToken ct)
    {
        if (await apps.FindLastDeploymentAsync(app.App.Id, ct).ConfigureAwait(false) is not { TaskId: { } taskId } last) return null;

        var version = await repository.QueryNoTracking<Release>(r => r.Id == last.ReleaseId).Select(r => r.Version).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var task = await tasks.GetServerTaskByIdNoTrackingAsync(taskId, ct).ConfigureAwait(false);

        if (!string.Equals(version, stored.Version, StringComparison.OrdinalIgnoreCase) || task?.State is null or TaskState.Failed or TaskState.Cancelled or TaskState.Cancelling or TaskState.TimedOut) return null;

        await starter.EnsureStartedAsync(taskId, ct).ConfigureAwait(false);

        return new PublishAppSourceResponseData { ProjectId = app.App.Id, EnvironmentId = last.EnvironmentId, ReleaseId = last.ReleaseId, DeploymentId = last.Id, TaskId = taskId, Version = stored.Version, Commit = fetched.Snapshot.Revision.Commit, AlreadyPublished = true };
    }

    private async Task<PublishAppSourceResponseData> PublishStoredAsync(AppWithSource app, BuiltInPackageVersionDto stored, Fetched fetched, CancellationToken ct)
    {
        var command = new PublishAppCommand { SpaceId = app.App.SpaceId, ProjectId = app.App.Id, PackageId = stored.PackageId, Version = stored.Version, PackageSha256 = stored.Sha256, SeenDeploymentId = app.Last?.Id };
        var published = await SendPublishAsync(command, ct).ConfigureAwait(false);
        var data = new PublishAppSourceResponseData { ProjectId = published.ProjectId, EnvironmentId = published.EnvironmentId, ReleaseId = published.ReleaseId, DeploymentId = published.DeploymentId, TaskId = published.TaskId, Version = stored.Version, Commit = fetched.Snapshot.Revision.Commit };

        await trace.KeepPublishTraceAsync(data, app.Place.Repository, ct).ConfigureAwait(false);

        return data;
    }

    // The words of publishing name fields this command does not have, so they end with where a person answers them.
    private async Task<PublishAppResponseData> SendPublishAsync(PublishAppCommand command, CancellationToken ct)
    {
        try
        {
            return (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command, ct).ConfigureAwait(false)).Data;
        }
        catch (Exception ex) when (CodeOf(ex) is { } code)
        {
            throw new AppSourcePublishRefusedException(code, $"{ex.Message} Version {command.Version} is stored and not published. A person decides this when they publish the app {OnThePage}.");
        }
    }

    private static string CodeOf(Exception ex) => ex switch
    {
        PublicValuesNotConfirmedException => AppSetupResultCodes.PublicValuesNotConfirmed,
        StepsChangedByHandException => AppSetupResultCodes.StepsChangedByHand,
        PackageScriptsNotRunException => AppSetupResultCodes.PackageScriptsNotRun,
        ReleaseWithoutSettingsException => AppSetupResultCodes.ReleaseWithoutSettings,
        _ => null
    };
}
