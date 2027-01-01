using System.Globalization;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Advice.Failures;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests;
using Squid.Message.Response;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppQueryService : IScopedDependency
{
    /// <summary>The apps of the space the caller may see, by name. Every one is a project publishing made; nothing is kept beside it.</summary>
    Task<PagedResult<AppDto>> GetAppsAsync(int spaceId, PagedRequest page, CancellationToken ct);

    Task<AppDetailDto> GetAppAsync(int spaceId, int projectId, CancellationToken ct);

    /// <summary>The servers an app can run on, usable ones first, the others with why not.</summary>
    Task<PagedResult<AppServerDto>> GetServersAsync(int spaceId, PagedRequest page, CancellationToken ct);
}

public sealed class AppQueryService(IAppQueryDataProvider data, IAppPlacementDataProvider placement, IAppPackageGuard packages, IFailureAdviceOffer advice, IAuthorizationService authorization, ICurrentUser currentUser) : IAppQueryService
{
    public const int MaxVersions = 30;

    public async Task<PagedResult<AppDto>> GetAppsAsync(int spaceId, PagedRequest page, CancellationToken ct)
    {
        var projects = await data.GetAppsAsync(spaceId, ct).ConfigureAwait(false);

        var shown = projects.Skip(page.Skip).Take(page.Take).ToList();

        if (shown.Count == 0) return new PagedResult<AppDto> { TotalCount = projects.Count };

        var facts = await LoadFactsAsync(spaceId, shown, ct).ConfigureAwait(false);

        return new PagedResult<AppDto> { Items = facts.Select(AppProjection.Describe<AppDto>).ToList(), TotalCount = projects.Count };
    }

    public async Task<AppDetailDto> GetAppAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var project = await placement.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);
        var facts = (await LoadFactsAsync(spaceId, [project], ct).ConfigureAwait(false))[0];
        var app = AppProjection.Describe<AppDetailDto>(facts);

        app.LastTaskId = facts.Latest?.TaskId;
        app.HealthPath = AppProjection.InputOf(facts, PlanInputNames.HealthPath);
        app.ContainerPort = int.TryParse(AppProjection.InputOf(facts, PlanInputNames.ContainerPort), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;
        app.Parts = PublishedProjectMarker.TryParse(project.Json).Parts is { Count: > 0 } parts ? PartInputs.AsUsed(parts, app.ContainerPort, app.HealthPath) : null;
        app.Versions = await LoadVersionsAsync(facts, ct).ConfigureAwait(false);

        await advice.OfferAsync(app.Problem?.Help, app.Problem?.Code, app.LastTaskId, spaceId, ct).ConfigureAwait(false);
        await DescribeUploadAsync(app, project, ct).ConfigureAwait(false);

        return app;
    }

    private async Task DescribeUploadAsync(AppDetailDto app, ProjectEntity project, CancellationToken ct)
    {
        if (!await MayChangeAsync(project, ct).ConfigureAwait(false)) return;

        app.UploadRefusal = await packages.FindRefusalAsync(project, ct).ConfigureAwait(false);
        app.CanUpload = app.UploadRefusal == null;
    }

    // As the upload itself is authorized.
    private async Task<bool> MayChangeAsync(ProjectEntity project, CancellationToken ct)
    {
        if (currentUser.IsInternal) return true;

        if (currentUser.Id is not { } userId) return false;

        var request = new PermissionCheckRequest { UserId = userId, Permission = Permission.ProcessEdit, SpaceId = project.SpaceId, Targets = [new ResourceScopeTarget(project.Id, project.ProjectGroupId)] };

        return (await authorization.CheckPermissionAsync(request, ct).ConfigureAwait(false)).IsAuthorized;
    }

    public async Task<PagedResult<AppServerDto>> GetServersAsync(int spaceId, PagedRequest page, CancellationToken ct)
    {
        var machines = await data.GetMachinesAsync(spaceId, ct).ConfigureAwait(false);
        var servers = machines.Where(AppServerRules.IsServer).Select(m => new AppServerDto { Id = m.Id, Name = m.Name, Reason = AppServerRules.ProblemOf(m) }).ToList();

        foreach (var server in servers) server.Available = server.Reason == null;

        return new PagedResult<AppServerDto> { Items = servers.OrderByDescending(s => s.Available).Skip(page.Skip).Take(page.Take).ToList(), TotalCount = servers.Count };
    }

    private async Task<List<AppProjection.AppFacts>> LoadFactsAsync(int spaceId, List<ProjectEntity> projects, CancellationToken ct)
    {
        var publishes = await data.GetLatestPublishesAsync(projects.Select(p => p.Id).ToList(), ct).ConfigureAwait(false);
        var machines = (await data.GetMachinesAsync(spaceId, ct).ConfigureAwait(false)).ToDictionary(m => m.Id);
        var inputs = (await data.GetInputsAsync(projects.Select(p => p.VariableSetId).ToList(), ct).ConfigureAwait(false)).ToLookup(i => i.VariableSetId);

        return projects.Select(project =>
        {
            var latest = AppProjection.LatestOf(publishes.Where(p => p.ProjectId == project.Id));
            var online = AppProjection.LastRunOf(publishes.Where(p => p.ProjectId == project.Id && p.EnvironmentId == latest?.EnvironmentId && p.State == TaskState.Success));

            return new AppProjection.AppFacts(project, latest, online, machines, inputs[project.VariableSetId].ToList());
        }).ToList();
    }

    private async Task<List<AppVersionDto>> LoadVersionsAsync(AppProjection.AppFacts facts, CancellationToken ct)
    {
        if (facts.Latest == null) return [];

        var publishes = await data.GetPublishesAsync(facts.Project.Id, facts.Latest.EnvironmentId, MaxVersions, ct).ConfigureAwait(false);
        var packages = await LoadPackagesAsync(facts.Project, publishes, ct).ConfigureAwait(false);
        var offered = new HashSet<int>();
        var canGoBack = AppProjection.SeesEveryServer(facts);

        return publishes.Select(p => new AppVersionDto
        {
            ReleaseId = p.ReleaseId,
            DeploymentId = p.DeploymentId,
            TaskId = p.TaskId,
            Version = p.Version,
            State = p.State,
            At = p.At,
            IsOnline = p.DeploymentId == facts.Online?.DeploymentId,
            CanGoBackTo = canGoBack && p.State == TaskState.Success && p.ReleaseId != facts.Online?.ReleaseId && offered.Add(p.ReleaseId),
            Problem = AppProjection.ProblemOf(p),
            PackageSha256 = packages.GetValueOrDefault(p.ReleaseId)?.Sha256,
            Origin = AppProjection.OriginOf(packages.GetValueOrDefault(p.ReleaseId))
        }).ToList();
    }

    // Somebody can add steps with other packages to an app's project. A release whose selections could then mean more than one version of the app's package says nothing.
    private async Task<Dictionary<int, AppReleasePackage>> LoadPackagesAsync(ProjectEntity app, List<AppPublish> publishes, CancellationToken ct)
    {
        if (PublishedProjectMarker.TryParse(app.Json)?.PackageId is not { Length: > 0 } packageId) return [];

        var releaseIds = publishes.Select(p => p.ReleaseId).Distinct().ToList();
        var used = await data.GetReleasePackagesAsync(releaseIds, app.SpaceId, packageId, ct).ConfigureAwait(false);

        return used.GroupBy(u => u.ReleaseId).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
    }
}
