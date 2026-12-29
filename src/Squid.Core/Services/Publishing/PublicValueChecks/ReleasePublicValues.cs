using Microsoft.EntityFrameworkCore.Storage;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>
/// Asks about public values before any release of an app that Squid builds, whoever makes it: the API, the Deploy page, a plan, a trigger. Publishing asks a person; here nobody can answer, so what is not confirmed is refused.
/// Every other project is left alone.
/// </summary>
public interface IReleasePublicValues : IScopedDependency
{
    /// <summary>
    /// Throws when the release would build a value nobody confirmed, or a version that cannot be looked at now. The versions are held first, so the file that is looked at is the one the release gets. Answers the transaction it
    /// opened for that, which the caller commits once the release is stored; null when there is nothing to hold, or the caller has one open already.
    /// </summary>
    Task<IDbContextTransaction> HoldConfirmedAsync(Project project, CreateReleaseCommand command, string askedSha256, CancellationToken ct);

    /// <summary>Throws what <see cref="HoldConfirmedAsync"/> throws, and holds nothing.</summary>
    Task EnsureConfirmedAsync(Project project, CreateReleaseCommand command, string askedSha256, CancellationToken ct);
}

internal sealed class ReleasePublicValues(IDeployRecipeRegistry registry, IPublishedProjectDataProvider projects, IBuiltInPackageDataProvider packages, IBuiltInPackageVersionLock versions, IPublicValueGuard guard, IRepository repository) : IReleasePublicValues
{
    public async Task<IDbContextTransaction> HoldConfirmedAsync(Project project, CreateReleaseCommand command, string askedSha256, CancellationToken ct)
    {
        if (!IsBuilt(project)) return null;

        var transaction = repository.Database.CurrentTransaction == null ? await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;

        try
        {
            await versions.HoldAsync(Selections(command), ct).ConfigureAwait(false);
            await EnsureConfirmedAsync(project, command, askedSha256, ct).ConfigureAwait(false);

            return transaction;
        }
        catch
        {
            if (transaction != null) await transaction.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    public async Task EnsureConfirmedAsync(Project project, CreateReleaseCommand command, string askedSha256, CancellationToken ct)
    {
        if (!IsBuilt(project)) return;

        foreach (var actionName in await projects.OwnedActionNamesAsync(project.DeploymentProcessId, SpecialVariables.ActionTypes.TentaclePackage, ct).ConfigureAwait(false))
            foreach (var package in await FindAsync(project, command, actionName, ct).ConfigureAwait(false))
            {
                // Publishing asked about exactly this file a moment ago. Without an encryption key its answer is stored nowhere.
                if (askedSha256 != null && string.Equals(package.Sha256, askedSha256, StringComparison.OrdinalIgnoreCase)) continue;
                if (BuildsItsOwn(project, package)) continue;

                guard.EnsureConfirmed(await guard.ReviewAsync(package, ct).ConfigureAwait(false));
            }
    }

    private bool IsBuilt(Project project) => PublishedProjectMarker.TryParse(project.Json) is { } app && (DockerfileOfApp.IsBuiltBy(app) || registry.Find(app.Recipe)?.Declaration.Builds == true);

    // A Dockerfile in the version goes before the one the app was given, and is built as it always was, without a question.
    private static bool BuildsItsOwn(Project project, BuiltInPackage package) => DockerfileOfApp.IsBuiltBy(PublishedProjectMarker.TryParse(project.Json)) && PackageFactsJson.Deserialize(package.Facts)?.Is(PackageFactKeys.MarkerDockerfile) == true;

    // Every file the step could get: a request may name the step more than once, and leave out the package's name or give another one. Without a version, as with a variable in its place, or with one that is not stored here
    // nobody can look into it before it is built.
    private async Task<List<BuiltInPackage>> FindAsync(Project project, CreateReleaseCommand command, string actionName, CancellationToken ct)
    {
        var chosen = (command.SelectedPackages ?? []).Where(p => string.Equals(p.ActionName, actionName, StringComparison.OrdinalIgnoreCase)).ToList();
        var found = new List<BuiltInPackage>();

        foreach (var selection in chosen)
        {
            var files = await FilesOfAsync(selection, PublishedProjectMarker.TryParse(project.Json).PackageId, ct).ConfigureAwait(false);

            if (files.Count == 0) throw new ReleaseBuiltVersionUnknownException(actionName);

            found.AddRange(files);
        }

        return chosen.Count > 0 ? found : throw new ReleaseBuiltVersionUnknownException(actionName);
    }

    private async Task<List<BuiltInPackage>> FilesOfAsync(CreateReleaseSelectedPackageDto selection, string packageId, CancellationToken ct)
    {
        var files = new List<BuiltInPackage>();

        if (string.IsNullOrWhiteSpace(selection.Version)) return files;

        foreach (var name in new[] { selection.PackageReferenceName, packageId }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (await packages.GetAsync(selection.FeedId, name, selection.Version, ct).ConfigureAwait(false) is { } file) files.Add(file);

        return files;
    }

    private static List<ReleaseSelectedPackage> Selections(CreateReleaseCommand command) =>
        (command.SelectedPackages ?? []).ConvertAll(p => new ReleaseSelectedPackage { ActionName = p.ActionName, FeedId = p.FeedId, PackageReferenceName = p.PackageReferenceName ?? string.Empty, Version = p.Version ?? string.Empty });
}
