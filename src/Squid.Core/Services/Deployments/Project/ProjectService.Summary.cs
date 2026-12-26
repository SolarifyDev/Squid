using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Deployments.Project;

public partial class ProjectService
{
    public async Task<GetProjectSummariesResponse> GetProjectSummariesAsync(
        GetProjectSummariesRequest request, CancellationToken cancellationToken)
    {
        var groups = await LoadProjectGroupsAsync(request, cancellationToken).ConfigureAwait(false);
        var projects = await LoadProjectsAsync(request, groups, cancellationToken).ConfigureAwait(false);
        var lifecycleEnvMap = await ResolveLifecycleEnvironmentIdsAsync(request.SpaceId, projects, cancellationToken).ConfigureAwait(false);
        var environments = await LoadEnvironmentsAsync(request, lifecycleEnvMap, cancellationToken).ConfigureAwait(false);
        var items = await LoadDashboardItemsAsync(projects, cancellationToken).ConfigureAwait(false);
        var projectDtos = await ToDtosAsync(projects, cancellationToken).ConfigureAwait(false);
        var summaries = BuildGroupSummaries(groups, projectDtos, lifecycleEnvMap);

        return new GetProjectSummariesResponse
        {
            Data = new GetProjectSummariesResponseData
            {
                Items = items,
                Groups = summaries,
                Environments = environments.Select(e => new ProjectDashboardEnvironmentDto { Id = e.Id, Name = e.Name }).ToList()
            }
        };
    }

    private async Task<List<Persistence.Entities.Deployments.ProjectGroup>> LoadProjectGroupsAsync(GetProjectSummariesRequest request, CancellationToken ct)
    {
        if (request.ProjectGroupIds is { Count: > 0 })
            return await _scopeFilter.FilterAsync(InRequestedSpace(await _projectGroupDataProvider.GetProjectGroupsAsync(request.ProjectGroupIds, ct).ConfigureAwait(false), g => g.SpaceId, request.SpaceId), ct).ConfigureAwait(false);

        var (_, groups) = await _projectGroupDataProvider.GetProjectGroupPagingAsync(spaceId: request.SpaceId, ct: ct).ConfigureAwait(false);

        return groups;
    }

    private async Task<List<Persistence.Entities.Deployments.Project>> LoadProjectsAsync(GetProjectSummariesRequest request, List<Persistence.Entities.Deployments.ProjectGroup> groups, CancellationToken ct)
    {
        if (request.ProjectIds is { Count: > 0 })
            return await _scopeFilter.FilterAsync(InRequestedSpace(await _projectDataProvider.GetProjectsAsync(request.ProjectIds, ct).ConfigureAwait(false), p => p.SpaceId, request.SpaceId), ct).ConfigureAwait(false);

        var allProjects = await _projectDataProvider.GetAllProjectsAsync(request.SpaceId, ct).ConfigureAwait(false);

        var groupIds = groups.Select(g => g.Id).ToHashSet();

        return await _scopeFilter.FilterAsync(allProjects.Where(p => groupIds.Contains(p.ProjectGroupId)), ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<int, HashSet<int>>> ResolveLifecycleEnvironmentIdsAsync(int? spaceId, List<Persistence.Entities.Deployments.Project> projects, CancellationToken ct)
    {
        var lifecycleIds = projects.Select(p => p.LifecycleId).Distinct().ToList();

        if (lifecycleIds.Count == 0) return new();

        var phases = await _lifeCycleDataProvider.GetPhasesByLifecycleIdsAsync(lifecycleIds, ct).ConfigureAwait(false);

        var phaseIds = phases.Select(p => p.Id).ToList();

        var phaseEnvironments = phaseIds.Count > 0
            ? await _lifeCycleDataProvider.GetPhaseEnvironmentsByPhaseIdsAsync(phaseIds, ct).ConfigureAwait(false)
            : new List<LifecyclePhaseEnvironment>();

        var phaseEnvLookup = phaseEnvironments
            .GroupBy(pe => pe.PhaseId)
            .ToDictionary(g => g.Key, g => g.Select(pe => pe.EnvironmentId).ToHashSet());

        var phasesByLifecycle = phases
            .GroupBy(p => p.LifecycleId)
            .ToDictionary(g => g.Key, g => g.ToList());

        HashSet<int> allEnvironmentIds = null;

        var result = new Dictionary<int, HashSet<int>>();

        foreach (var lifecycleId in lifecycleIds)
        {
            if (!phasesByLifecycle.TryGetValue(lifecycleId, out var lifecyclePhases) || lifecyclePhases.Count == 0)
            {
                allEnvironmentIds ??= await LoadAllEnvironmentIdsAsync(spaceId, ct).ConfigureAwait(false);
                result[lifecycleId] = allEnvironmentIds;
                continue;
            }

            var envIds = new HashSet<int>();
            var explicitEnvIds = new HashSet<int>();

            foreach (var phase in lifecyclePhases)
            {
                if (phaseEnvLookup.TryGetValue(phase.Id, out var phaseEnvIds) && phaseEnvIds.Count > 0)
                {
                    envIds.UnionWith(phaseEnvIds);
                    explicitEnvIds.UnionWith(phaseEnvIds);
                }
            }

            var hasEmptyPhase = lifecyclePhases.Any(p =>
                !phaseEnvLookup.TryGetValue(p.Id, out var ids) || ids.Count == 0);

            if (hasEmptyPhase)
            {
                allEnvironmentIds ??= await LoadAllEnvironmentIdsAsync(spaceId, ct).ConfigureAwait(false);

                foreach (var envId in allEnvironmentIds)
                {
                    if (!explicitEnvIds.Contains(envId))
                        envIds.Add(envId);
                }
            }

            result[lifecycleId] = envIds;
        }

        return result;
    }

    private async Task<HashSet<int>> LoadAllEnvironmentIdsAsync(int? spaceId, CancellationToken ct)
    {
        var (_, environments) = await _environmentDataProvider.GetEnvironmentPagingAsync(spaceId: spaceId, cancellationToken: ct).ConfigureAwait(false);

        return environments.Select(e => e.Id).ToHashSet();
    }

    private async Task<List<DeploymentEnvironment>> LoadEnvironmentsAsync(
        GetProjectSummariesRequest request, Dictionary<int, HashSet<int>> lifecycleEnvMap, CancellationToken ct)
    {
        var environmentIds = request.EnvironmentIds is { Count: > 0 } ? request.EnvironmentIds : lifecycleEnvMap.Values.SelectMany(ids => ids).Distinct().ToList();

        if (environmentIds.Count == 0) return new();

        var environments = await _environmentDataProvider.GetEnvironmentsByIdsAsync(environmentIds, ct).ConfigureAwait(false);

        return await _scopeFilter.FilterAsync(InRequestedSpace(environments, e => e.SpaceId, request.SpaceId), ct).ConfigureAwait(false);
    }

    // Rows asked for by id are kept only when they belong to the space the dashboard is read in; a request naming no space (none or 0) keeps them all, as before.
    private static List<T> InRequestedSpace<T>(IEnumerable<T> rows, Func<T, int> spaceOf, int? spaceId) => rows.Where(row => spaceId is null or <= 0 || spaceOf(row) == spaceId).ToList();

    private async Task<List<ProjectDashboardItemDto>> LoadDashboardItemsAsync(List<Persistence.Entities.Deployments.Project> projects, CancellationToken ct)
    {
        var projectIds = projects.Select(p => p.Id).ToList();

        if (projectIds.Count == 0) return new();

        var query = await _scopeFilter.RestrictAsync(
            _repository.QueryNoTracking<Deployment>(d => projectIds.Contains(d.ProjectId) && d.MachineId == 0), ct).ConfigureAwait(false);

        var discreteProjectIds = projects.Where(p => p.DiscreteChannelRelease).Select(p => p.Id).ToHashSet();
        var deployments = SelectLatestDeployments(await LoadLatestDeploymentPerChannelAsync(query, ct).ConfigureAwait(false), discreteProjectIds);

        if (deployments.Count == 0) return new();

        var taskIds = deployments
            .Where(d => d.TaskId.HasValue)
            .Select(d => d.TaskId.Value)
            .Distinct()
            .ToList();

        var releaseIds = deployments
            .Select(d => d.ReleaseId)
            .Distinct()
            .ToList();

        var channelIds = deployments
            .Select(d => d.ChannelId)
            .Distinct()
            .ToList();

        var tasks = await _repository
            .QueryNoTracking<ServerTaskEntity>(t => taskIds.Contains(t.Id))
            .ToListAsync(ct).ConfigureAwait(false);

        var releases = await _repository
            .QueryNoTracking<ReleaseEntity>(r => releaseIds.Contains(r.Id))
            .ToListAsync(ct).ConfigureAwait(false);

        var channels = await _channelDataProvider.GetChannelsAsync(channelIds, ct).ConfigureAwait(false);

        var taskMap = tasks.ToDictionary(t => t.Id);
        var releaseMap = releases.ToDictionary(r => r.Id);
        var channelMap = channels.ToDictionary(c => c.Id);

        return deployments
            .Where(d => d.TaskId.HasValue && taskMap.ContainsKey(d.TaskId.Value) && releaseMap.ContainsKey(d.ReleaseId))
            .Select(d => BuildDashboardItem(d, taskMap[d.TaskId.Value], releaseMap[d.ReleaseId], channelMap))
            .ToList();
    }

    // The database picks the newest deployment per channel (DISTINCT-ON style ROW_NUMBER): the dashboard shows a handful per project and is
    // refreshed every few seconds, while the history behind it can hold many thousands. The newest of a whole environment is one of these too.
    private static async Task<List<Deployment>> LoadLatestDeploymentPerChannelAsync(IQueryable<Deployment> deployments, CancellationToken ct)
    {
        return await deployments
            .GroupBy(d => new { d.ProjectId, d.EnvironmentId, d.ChannelId })
            .Select(g => g.OrderByDescending(d => d.CreatedDate).ThenByDescending(d => d.Id).First())
            .ToListAsync(ct).ConfigureAwait(false);
    }

    private static List<Deployment> SelectLatestDeployments(List<Deployment> deployments, HashSet<int> discreteProjectIds)
    {
        var discrete = deployments
            .Where(d => discreteProjectIds.Contains(d.ProjectId))
            .GroupBy(d => (d.ProjectId, d.EnvironmentId, d.ChannelId))
            .Select(g => g.OrderByDescending(d => d.CreatedDate).ThenByDescending(d => d.Id).First());

        var standard = deployments
            .Where(d => !discreteProjectIds.Contains(d.ProjectId))
            .GroupBy(d => (d.ProjectId, d.EnvironmentId))
            .Select(g => g.OrderByDescending(d => d.CreatedDate).ThenByDescending(d => d.Id).First());

        return discrete.Concat(standard).ToList();
    }

    private static ProjectDashboardItemDto BuildDashboardItem(Deployment deployment, ServerTaskEntity task, ReleaseEntity release, Dictionary<int, Persistence.Entities.Deployments.Channel> channelMap)
    {
        channelMap.TryGetValue(deployment.ChannelId, out var channel);

        return new ProjectDashboardItemDto
        {
            DeploymentId = deployment.Id,
            ProjectId = deployment.ProjectId,
            EnvironmentId = deployment.EnvironmentId,
            ChannelId = deployment.ChannelId,
            ChannelName = channel?.Name ?? string.Empty,
            ReleaseVersion = release.Version,
            State = task.State,
            CompletedTime = task.CompletedTime,
            HasWarningsOrErrors = task.HasWarningsOrErrors
        };
    }

    private static List<ProjectGroupSummaryDto> BuildGroupSummaries(List<Persistence.Entities.Deployments.ProjectGroup> groups, List<ProjectDto> projects, Dictionary<int, HashSet<int>> lifecycleEnvMap)
    {
        var projectsByGroup = projects
            .GroupBy(p => p.ProjectGroupId)
            .ToDictionary(g => g.Key, g => g.ToList());

        return groups.Select(g =>
        {
            projectsByGroup.TryGetValue(g.Id, out var groupProjects);

            var envIds = (groupProjects ?? [])
                .SelectMany(p => lifecycleEnvMap.TryGetValue(p.LifecycleId, out var ids) ? ids : [])
                .Distinct()
                .ToList();

            return new ProjectGroupSummaryDto
            {
                Id = g.Id,
                Name = g.Name,
                Description = g.Description,
                Slug = g.Slug,
                Projects = groupProjects ?? [],
                EnvironmentIds = envIds
            };
        }).ToList();
    }
}
