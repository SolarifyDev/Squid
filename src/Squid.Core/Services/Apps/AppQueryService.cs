using System.Globalization;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppQueryService : IScopedDependency
{
    /// <summary>The apps of the space the caller may see, by name. Every one is a project publishing made; nothing is kept beside it.</summary>
    Task<List<AppDto>> GetAppsAsync(int spaceId, CancellationToken ct);

    Task<AppDetailDto> GetAppAsync(int spaceId, int projectId, CancellationToken ct);

    /// <summary>The servers an app can run on, usable ones first, the others with why not.</summary>
    Task<List<AppServerDto>> GetServersAsync(int spaceId, CancellationToken ct);
}

public sealed class AppQueryService(IAppQueryDataProvider data, IAppPlacementDataProvider placement) : IAppQueryService
{
    public const int MaxVersions = 30;

    public async Task<List<AppDto>> GetAppsAsync(int spaceId, CancellationToken ct)
    {
        var projects = await data.GetAppsAsync(spaceId, ct).ConfigureAwait(false);

        if (projects.Count == 0) return [];

        var facts = await LoadFactsAsync(spaceId, projects, ct).ConfigureAwait(false);

        return facts.Select(AppProjection.Describe<AppDto>).ToList();
    }

    public async Task<AppDetailDto> GetAppAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var project = await placement.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);
        var facts = (await LoadFactsAsync(spaceId, [project], ct).ConfigureAwait(false))[0];
        var app = AppProjection.Describe<AppDetailDto>(facts);

        app.LastTaskId = facts.Latest?.TaskId;
        app.HealthPath = AppProjection.InputOf(facts, PlanInputNames.HealthPath);
        app.ContainerPort = int.TryParse(AppProjection.InputOf(facts, PlanInputNames.ContainerPort), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;
        app.Versions = await LoadVersionsAsync(facts, ct).ConfigureAwait(false);

        return app;
    }

    public async Task<List<AppServerDto>> GetServersAsync(int spaceId, CancellationToken ct)
    {
        var machines = await data.GetMachinesAsync(spaceId, ct).ConfigureAwait(false);
        var servers = machines.Where(AppServerRules.IsServer).Select(m => new AppServerDto { Id = m.Id, Name = m.Name, Reason = AppServerRules.ProblemOf(m) }).ToList();

        foreach (var server in servers) server.Available = server.Reason == null;

        return servers.OrderByDescending(s => s.Available).ToList();
    }

    private async Task<List<AppProjection.AppFacts>> LoadFactsAsync(int spaceId, List<ProjectEntity> projects, CancellationToken ct)
    {
        var publishes = await data.GetLatestPublishesAsync(projects.Select(p => p.Id).ToList(), ct).ConfigureAwait(false);
        var machines = (await data.GetMachinesAsync(spaceId, ct).ConfigureAwait(false)).ToDictionary(m => m.Id);
        var inputs = (await data.GetInputsAsync(projects.Select(p => p.VariableSetId).ToList(), ct).ConfigureAwait(false)).ToLookup(i => i.VariableSetId);

        return projects.Select(project =>
        {
            var latest = publishes.Where(p => p.ProjectId == project.Id).MaxBy(p => p.DeploymentId);
            var online = publishes.Where(p => p.ProjectId == project.Id && p.EnvironmentId == latest?.EnvironmentId && p.State == TaskState.Success).MaxBy(p => p.DeploymentId);

            return new AppProjection.AppFacts(project, latest, online, machines, inputs[project.VariableSetId].ToList());
        }).ToList();
    }

    private async Task<List<AppVersionDto>> LoadVersionsAsync(AppProjection.AppFacts facts, CancellationToken ct)
    {
        if (facts.Latest == null) return [];

        var publishes = await data.GetPublishesAsync(facts.Project.Id, facts.Latest.EnvironmentId, MaxVersions, ct).ConfigureAwait(false);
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
            Problem = AppProjection.ProblemOf(p)
        }).ToList();
    }
}
