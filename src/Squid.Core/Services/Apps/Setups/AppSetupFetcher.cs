using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Identity.Acting;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupFetcher : IScopedDependency
{
    /// <summary>
    /// Fetches what the run is to publish and stores it as a version of the run's package, as whoever started it. May be called again after any interruption: the same content is the same version. Throws
    /// <see cref="GitSourceException"/> and <see cref="AppSetupSourceEmptyException"/>, whose words are for the person, and what storing a version throws.
    /// </summary>
    /// <returns>False when the claim no longer holds the run.</returns>
    Task<bool> FetchAsync(AppSetupRun run, int claim, CancellationToken ct);
}

public sealed class AppSetupFetcher(IGitSourceLocator locator, IGitSnapshotWriter snapshots, IAppSetupStore store, IActingPersonRunner people) : IAppSetupFetcher
{
    public async Task<bool> FetchAsync(AppSetupRun run, int claim, CancellationToken ct)
    {
        var source = AppSetupSources.Read(run.Source);
        var directory = Directory.CreateTempSubdirectory("squid-source-").FullName;

        try
        {
            var zip = Path.Combine(directory, "source.zip");

            // The address is typed by somebody who may publish an app, not by somebody who may look into the server's network.
            var location = await locator.LocateAsync(new GitSource(source.Address) { PublicOnly = true }, ct).ConfigureAwait(false);
            var snapshot = await snapshots.WriteAsync(location, zip, ct).ConfigureAwait(false);

            EnsureNotEmpty(snapshot);

            var stored = await StoreAsync(run, source, OriginOf(location, snapshot), zip, ct).ConfigureAwait(false);

            return await store.KeepFetchedAsync(run.Id, claim, new AppSetupFetched(stored.Version, stored.Sha256, AppSetupSources.Of(source, location, snapshot)), ct).ConfigureAwait(false);
        }
        finally
        {
            GitFetchedRepository.Delete(directory);
        }
    }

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
