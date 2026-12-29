using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Identity.Acting;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupFetcher : IScopedDependency
{
    /// <summary>
    /// Fetches what the run is to publish and stores it as a version of the run's package, as whoever started it. May be called again after any interruption: the same content is the same version. Throws
    /// <see cref="GitSourceException"/>, <see cref="AppSourceAccessException"/> and <see cref="AppSetupSourceEmptyException"/>, whose words are for the person, and what storing a version throws.
    /// </summary>
    /// <returns>False when the claim no longer holds the run.</returns>
    Task<bool> FetchAsync(AppSetupRun run, int claim, CancellationToken ct);
}

public sealed class AppSetupFetcher(IGitSourceLocator locator, IGitSnapshotWriter snapshots, IAppSetupStore store, IAppSourceStore appSources, IAppSourceTokens tokens, IAppSourceService trace, IActingPersonRunner people) : IAppSetupFetcher
{
    public async Task<bool> FetchAsync(AppSetupRun run, int claim, CancellationToken ct)
    {
        var source = AppSetupSources.Read(run.Source);
        var place = AppSourcePlace.Of(source.Address);
        var (isHeld, token) = await appSources.FindTokenAsync(run.Id, claim, place.Repository, ct).ConfigureAwait(false);

        if (!isHeld) return false;

        var directory = Directory.CreateTempSubdirectory("squid-source-").FullName;

        try
        {
            var zip = Path.Combine(directory, "source.zip");

            var (location, snapshot) = await ReadAsync(run, claim, place, token, zip, ct).ConfigureAwait(false);
            var stored = await StoreAsync(run, source, OriginOf(location, snapshot), zip, ct).ConfigureAwait(false);
            var fetched = new AppSetupFetched(stored.Version, stored.Sha256, AppSetupSources.Of(source, location, snapshot), place);

            if (await store.KeepFetchedAsync(run.Id, claim, fetched, ct).ConfigureAwait(false) is not { } change) return false;

            await KeepTraceAsync(run, change, ct).ConfigureAwait(false);

            return true;
        }
        finally
        {
            GitFetchedRepository.Delete(directory);
        }
    }

    private async Task<(GitLocation Location, GitSnapshot Snapshot)> ReadAsync(AppSetupRun run, int claim, AppSourcePlace place, AppSourceToken token, string zip, CancellationToken ct)
    {
        // The address is typed by somebody who may publish an app, not by somebody who may look into the server's network.
        var source = new GitSource(place.Address, Credential: tokens.Read(token?.Protected, place.Repository)) { PublicOnly = true };

        try
        {
            var location = await locator.LocateAsync(source, ct).ConfigureAwait(false);
            var snapshot = await snapshots.WriteAsync(location, zip, ct).ConfigureAwait(false);

            EnsureNotEmpty(snapshot);

            return (location, snapshot);
        }
        // Hosts answer "not found" for a repository a token may not read, too.
        catch (GitSourceException ex) when (ex.Kind is GitSourceErrorKind.RepositoryNotFoundOrPrivate or GitSourceErrorKind.CredentialRejected)
        {
            if (token == null) throw AppSourceAccessException.NeedsToken();
            if (!token.IsGiven) await appSources.MarkRefusedAsync(token.Protected, ct).ConfigureAwait(false);

            throw AppSourceAccessException.Refused();
        }
        catch (Exception ex) when (token is { IsGiven: true } && WasLetIn(ex, place.Address))
        {
            await KeepTraceAsync(run, await appSources.KeepTokenAsync(run.Id, claim, place.Repository, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            throw;
        }
    }

    // The host took the token and only the address was wrong. A branch whose name cannot exist was never asked for.
    private static bool WasLetIn(Exception ex, string address) => ex switch
    {
        AppSetupSourceEmptyException => true,
        GitSourceException { Kind: GitSourceErrorKind.FolderNotFound } => true,
        GitSourceException { Kind: GitSourceErrorKind.ReferenceNotFound } => GitAddress.TryRead(address, out var read) && (read.Path == null || GitNames.IsShortReference(read.Path.Split('/')[0])),
        _ => false
    };

    private Task KeepTraceAsync(AppSetupRun run, AppSourceTokenChange change, CancellationToken ct) => run.ProjectId is { } projectId ? trace.KeepTraceAsync(run.SpaceId, projectId, change, run.UserId, ct) : Task.CompletedTask;

    private static void EnsureNotEmpty(GitSnapshot snapshot)
    {
        if (snapshot.FileCount == 0) throw new AppSetupSourceEmptyException(snapshot.LeftOut.Concat(snapshot.LinksLeftOut).ToList());
    }

    private static PackageOrigin OriginOf(GitLocation location, GitSnapshot snapshot) => new()
    {
        Kind = PackageOriginKinds.Git,
        Repository = snapshot.Revision.Url,
        Reference = snapshot.Revision.Reference,
        Folder = location.Folder,
        Commit = snapshot.Revision.Commit
    };

    private async Task<BuiltInPackageVersionDto> StoreAsync(AppSetupRun run, AppSetupSourceDto source, PackageOrigin origin, string zip, CancellationToken ct)
    {
        await using var content = File.OpenRead(zip);

        var command = new StoreAppSourceCommand { SpaceId = run.SpaceId, ProjectId = run.ProjectId, PackageId = run.PackageId, PackageNamedBySquid = source.PackageNamedBySquid, Origin = origin, Content = content, SizeBytes = content.Length };
        var person = new ActingPerson(run.UserId, run.SpaceId, run.ApiKeyId, run.SignInVersion);
        var stored = await people.RunAsync(person, (mediator, token) => mediator.SendAsync<StoreAppSourceCommand, StoreAppSourceResponse>(command, token), ct).ConfigureAwait(false);

        return stored.Data.Package;
    }
}
