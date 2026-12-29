using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Machines;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Apps;

/// <summary>One publish of an app: a deployment with its release and the state of its task.</summary>
public sealed record AppPublish(int DeploymentId, int ProjectId, int EnvironmentId, int ReleaseId, string Version, int? TaskId, string State, string TaskJson, string DeploymentJson, DateTimeOffset At);

/// <summary>A value publishing keeps for one environment of an app.</summary>
public sealed record AppInputValue(int VariableSetId, string EnvironmentId, string Name, string Value);

/// <summary>The stored package version a release of an app uses, with where it came from.</summary>
public sealed record AppReleasePackage(int ReleaseId, int PackageRowId, string Origin, string Sha256, string UploadedBy);

/// <summary>The reads behind the Apps pages, each narrowed to what the caller may see.</summary>
public interface IAppQueryDataProvider : IScopedDependency
{
    /// <summary>The projects publishing made, by name.</summary>
    Task<List<ProjectEntity>> GetAppsAsync(int spaceId, CancellationToken ct);

    /// <summary>For each app the newest publish and the newest one that succeeded, per environment.</summary>
    Task<List<AppPublish>> GetLatestPublishesAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct);

    Task<List<AppPublish>> GetPublishesAsync(int projectId, int environmentId, int limit, CancellationToken ct);

    /// <summary>The versions of the app's own package its releases use, as far as they are still stored.</summary>
    Task<List<AppReleasePackage>> GetReleasePackagesAsync(IReadOnlyCollection<int> releaseIds, int spaceId, string packageId, CancellationToken ct);

    Task<List<Machine>> GetMachinesAsync(int spaceId, CancellationToken ct);

    Task<List<AppInputValue>> GetInputsAsync(IReadOnlyCollection<int> variableSetIds, CancellationToken ct);

    /// <summary>The https names of the apps, as long as https of their server is on.</summary>
    Task<List<AppAddress>> GetAddressesAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct);
}

public sealed class AppQueryDataProvider(IRepository repository, IResourceScopeFilter scopes) : IAppQueryDataProvider
{
    public async Task<List<ProjectEntity>> GetAppsAsync(int spaceId, CancellationToken ct)
    {
        var marked = repository.QueryNoTracking<ProjectEntity>(p => p.SpaceId == spaceId && p.Json.Contains(PublishedProjectMarker.JsonKey));
        var visible = await scopes.RestrictAsync(marked, ct).ConfigureAwait(false);
        var projects = await visible.OrderBy(p => p.Name).ToListAsync(ct).ConfigureAwait(false);

        return projects.Where(p => PublishedProjectMarker.TryParse(p.Json) != null).ToList();
    }

    public async Task<List<AppPublish>> GetLatestPublishesAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        var deployments = await DeploymentsAsync(d => projectIds.Contains(d.ProjectId), ct).ConfigureAwait(false);
        var succeeded = from d in deployments join t in repository.QueryNoTracking<ServerTaskEntity>(t => t.State == TaskState.Success) on d.TaskId equals t.Id select d;

        var newest = await deployments.GroupBy(d => new { d.ProjectId, d.EnvironmentId }).Select(g => g.Max(d => d.Id)).ToListAsync(ct).ConfigureAwait(false);
        var newestGood = await succeeded.GroupBy(d => new { d.ProjectId, d.EnvironmentId }).Select(g => g.Max(d => d.Id)).ToListAsync(ct).ConfigureAwait(false);
        var ids = newest.Union(newestGood).ToList();

        return await Publishes(repository.QueryNoTracking<Deployment>(d => ids.Contains(d.Id))).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<AppPublish>> GetPublishesAsync(int projectId, int environmentId, int limit, CancellationToken ct)
    {
        var deployments = await DeploymentsAsync(d => d.ProjectId == projectId && d.EnvironmentId == environmentId, ct).ConfigureAwait(false);

        return await Publishes(deployments.OrderByDescending(d => d.Id).Take(limit)).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<AppReleasePackage>> GetReleasePackagesAsync(IReadOnlyCollection<int> releaseIds, int spaceId, string packageId, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();
        var selected = from s in repository.QueryNoTracking<ReleaseSelectedPackage>(s => releaseIds.Contains(s.ReleaseId))
                       join p in repository.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId && p.PackageId.ToLower() == lowered) on new { s.FeedId, s.Version } equals new { p.FeedId, p.Version }
                       join u in repository.QueryNoTracking<UserAccount>(u => u.Id != CurrentUsers.InternalUser.Id) on p.PublishedBy equals u.Id into users
                       from u in users.DefaultIfEmpty()
                       select new AppReleasePackage(s.ReleaseId, p.Id, p.Origin, p.Sha256, string.IsNullOrEmpty(u.DisplayName) ? u.UserName : u.DisplayName);

        return await selected.Distinct().ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<Machine>> GetMachinesAsync(int spaceId, CancellationToken ct)
    {
        var machines = await repository.QueryNoTracking<Machine>(m => m.SpaceId == spaceId).OrderBy(m => m.Name).ToListAsync(ct).ConfigureAwait(false);

        // A machine's environments are a list in one column, so its scope is checked on the loaded rows.
        return await scopes.FilterAsync(machines, ct).ConfigureAwait(false);
    }

    public async Task<List<AppInputValue>> GetInputsAsync(IReadOnlyCollection<int> variableSetIds, CancellationToken ct)
    {
        var values = from v in repository.QueryNoTracking<Variable>(v => variableSetIds.Contains(v.VariableSetId) && v.Name.StartsWith(PlanInputVariables.Prefix))
                     join s in repository.QueryNoTracking<VariableScope>(s => s.ScopeType == VariableScopeType.Environment) on v.Id equals s.VariableId
                     select new AppInputValue(v.VariableSetId, s.ScopeValue, v.Name, v.Value);

        return await values.ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<AppAddress>> GetAddressesAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        var addresses = from a in repository.QueryNoTracking<AppAddress>(a => projectIds.Contains(a.ProjectId))
                        join s in repository.QueryNoTracking<ServerHttps>(s => s.State == ServerHttpsStates.On) on a.MachineId equals s.MachineId
                        select a;

        return await addresses.ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<IQueryable<Deployment>> DeploymentsAsync(Expression<Func<Deployment, bool>> filter, CancellationToken ct) => await scopes.RestrictAsync(repository.QueryNoTracking(filter), ct).ConfigureAwait(false);

    private IQueryable<AppPublish> Publishes(IQueryable<Deployment> deployments)
    {
        return from d in deployments
               join r in repository.QueryNoTracking<ReleaseEntity>() on d.ReleaseId equals r.Id
               join t in repository.QueryNoTracking<ServerTaskEntity>() on d.TaskId equals t.Id into tasks
               from t in tasks.DefaultIfEmpty()
               orderby d.Id descending
               select new AppPublish(d.Id, d.ProjectId, d.EnvironmentId, d.ReleaseId, r.Version, d.TaskId, t.State, t.JSON, d.Json, d.CreatedDate);
    }
}
