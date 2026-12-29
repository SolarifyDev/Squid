using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Publishing;
using Squid.Message.Models.Apps;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

/// <summary>Decides from what is stored, never from what a request says, which package is an app's own and whether something else uses it too.</summary>
public interface IAppPackageGuard : IScopedDependency
{
    /// <summary>The one package the steps publishing made take from the built-in feed, when it is also the one the app is known by. Throws <see cref="AppUploadRefusedException"/> otherwise.</summary>
    Task<string> GetOwnPackageAsync(ProjectEntity app, CancellationToken ct);

    /// <summary>As <see cref="GetOwnPackageAsync"/>, and nothing else in the space uses it.</summary>
    Task<string> GetExclusivePackageAsync(ProjectEntity app, CancellationToken ct);

    /// <summary>For a new app: throws <see cref="AppAlreadyExistsException"/> when the package is an app already, with its name when the caller may see it.</summary>
    Task EnsureIsNoAppAsync(int spaceId, string packageId, CancellationToken ct);

    /// <summary>Why a version cannot be uploaded through the app, one of <see cref="AppUploadRefusals"/>; null when it can.</summary>
    Task<string> FindRefusalAsync(ProjectEntity app, CancellationToken ct);
}

public sealed class AppPackageGuard(IAppPackageDataProvider data, IPublishedProjectDataProvider publishedProjects, IResourceScopeFilter scopeFilter) : IAppPackageGuard
{
    public async Task<string> GetOwnPackageAsync(ProjectEntity app, CancellationToken ct) => (await FindOwnAsync(app, ct).ConfigureAwait(false)).PackageId;

    public async Task<string> GetExclusivePackageAsync(ProjectEntity app, CancellationToken ct)
    {
        var (feedId, packageId) = await FindOwnAsync(app, ct).ConfigureAwait(false);

        if (await IsUsedElsewhereAsync(app, feedId, packageId, ct).ConfigureAwait(false))
            throw new AppUploadRefusedException(app.Name, AppUploadRefusals.UsedElsewhere);

        return packageId;
    }

    public async Task EnsureIsNoAppAsync(int spaceId, string packageId, CancellationToken ct)
    {
        var existing = await publishedProjects.FindByPackageAsync(spaceId, packageId?.Trim(), ct).ConfigureAwait(false);

        if (existing == null) return;

        var visible = await scopeFilter.FilterAsync([existing], ct).ConfigureAwait(false);

        throw new AppAlreadyExistsException(packageId, visible.SingleOrDefault()?.Name);
    }

    public async Task<string> FindRefusalAsync(ProjectEntity app, CancellationToken ct)
    {
        try
        {
            await GetExclusivePackageAsync(app, ct).ConfigureAwait(false);

            return null;
        }
        catch (AppUploadRefusedException refused)
        {
            return refused.Code;
        }
    }

    private async Task<(int FeedId, string PackageId)> FindOwnAsync(ProjectEntity app, CancellationToken ct)
    {
        if (await data.FindBuiltInFeedIdAsync(app.SpaceId, ct).ConfigureAwait(false) is not { } feedId)
            throw new AppUploadRefusedException(app.Name, AppUploadRefusals.NoSinglePackage);

        var properties = await data.GetOwnedPropertiesAsync(app, ct).ConfigureAwait(false);
        var packageIds = AppPackageReferences.Read(properties, feedId).Select(r => r.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (packageIds.Count != 1 || !string.Equals(packageIds[0], PublishedProjectMarker.TryParse(app.Json)?.PackageId, StringComparison.OrdinalIgnoreCase))
            throw new AppUploadRefusedException(app.Name, AppUploadRefusals.NoSinglePackage);

        return (feedId, packageIds[0]);
    }

    private async Task<bool> IsUsedElsewhereAsync(ProjectEntity app, int feedId, string packageId, CancellationToken ct)
    {
        if (await data.IsAnotherAppAsync(app, packageId, ct).ConfigureAwait(false)) return true;

        var elsewhere = AppPackageReferences.Read(await data.GetPropertiesElsewhereAsync(app, packageId, ct).ConfigureAwait(false), feedId).ToList();

        if (elsewhere.Any(r => string.Equals(r.PackageId, packageId, StringComparison.OrdinalIgnoreCase))) return true;

        return await CanAVariableBeItAsync(elsewhere.Where(r => AppPackageReferences.IsTemplate(r.PackageId)).ToList(), packageId, ct).ConfigureAwait(false);
    }

    private async Task<bool> CanAVariableBeItAsync(List<(int ProjectId, string PackageId)> templates, string packageId, CancellationToken ct)
    {
        if (templates.Count == 0) return false;

        var variables = await data.GetVariablesAsync(templates.Select(t => t.ProjectId).Distinct().ToList(), packageId, ct).ConfigureAwait(false);
        var byProject = variables.GroupBy(v => v.ProjectId).ToDictionary(g => g.Key, g => g.ToLookup(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase));

        return templates.Any(t => byProject.TryGetValue(t.ProjectId, out var values) && AppPackageReferences.CanBecome(t.PackageId, packageId, values));
    }
}
