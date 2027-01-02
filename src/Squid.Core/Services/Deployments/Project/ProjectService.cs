using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Spaces;
using Squid.Core.Utils;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Events.Deployments.Project;
using Squid.Message.Models.Deployments.Project;
using Squid.Core.Services.ProjectTriggers.Scheduled;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Project;

public interface IProjectService : IScopedDependency
{
    Task<ProjectCreatedEvent> CreateProjectAsync(CreateProjectCommand command, CancellationToken cancellationToken);

    /// <summary>For publishing only: as <see cref="CreateProjectAsync"/>, and the publish marker in the project's Json is kept.</summary>
    Task<ProjectCreatedEvent> CreatePublishedProjectAsync(CreateProjectCommand command, CancellationToken cancellationToken);

    Task<ProjectUpdatedEvent> UpdateProjectAsync(UpdateProjectCommand command, CancellationToken cancellationToken);

    Task<ProjectDeletedEvent> DeleteProjectsAsync(DeleteProjectsCommand command, CancellationToken cancellationToken);

    Task<GetProjectsResponse> GetProjectsAsync(GetProjectsRequest request, CancellationToken cancellationToken);

    Task<ListProjectsResponse> ListProjectsAsync(ListProjectsRequest request, CancellationToken cancellationToken);

    Task<GetProjectResponse> GetProjectByIdAsync(int id, CancellationToken cancellationToken);

    Task<GetProjectSummariesResponse> GetProjectSummariesAsync(GetProjectSummariesRequest request, CancellationToken cancellationToken);

    Task<GetProjectProgressionResponse> GetProjectProgressionAsync(GetProjectProgressionRequest request, CancellationToken cancellationToken);
}

public partial class ProjectService : IProjectService
{
    private readonly IMapper _mapper;
    private readonly IRepository _repository;
    private readonly IProjectDataProvider _projectDataProvider;
    private readonly IVariableDataProvider _variableDataProvider;
    private readonly IDeploymentProcessDataProvider _processDataProvider;
    private readonly IChannelDataProvider _channelDataProvider;
    private readonly IProjectGroupDataProvider _projectGroupDataProvider;
    private readonly IEnvironmentDataProvider _environmentDataProvider;
    private readonly ILifeCycleDataProvider _lifeCycleDataProvider;
    private readonly ILifecycleProgressionEvaluator _progressionEvaluator;
    private readonly ILifecycleResolver _lifecycleResolver;
    private readonly IDeploymentCompletionDataProvider _deploymentCompletionDataProvider;
    private readonly IResourceScopeFilter _scopeFilter;
    private readonly ISpaceReferenceValidator _spaceReferences;
    private readonly IRoleGivingGuard _roleGiving;
    private readonly IRoleGivingTransaction _roleGivingTransaction;
    private readonly IReleaseDeployabilityReader _releaseDeployability;
    private readonly IRunbookAggregateDataProvider _runbookAggregateDataProvider;
    private readonly IGenericDataProvider _genericDataProvider;

    public ProjectService(
        IMapper mapper,
        IRepository repository,
        IProjectDataProvider projectDataProvider,
        IVariableDataProvider variableDataProvider,
        IDeploymentProcessDataProvider processDataProvider,
        IChannelDataProvider channelDataProvider,
        IProjectGroupDataProvider projectGroupDataProvider,
        IEnvironmentDataProvider environmentDataProvider,
        ILifeCycleDataProvider lifeCycleDataProvider,
        ILifecycleProgressionEvaluator progressionEvaluator,
        ILifecycleResolver lifecycleResolver,
        IDeploymentCompletionDataProvider deploymentCompletionDataProvider,
        IResourceScopeFilter scopeFilter,
        ISpaceReferenceValidator spaceReferences,
        IRoleGivingGuard roleGiving,
        IRoleGivingTransaction roleGivingTransaction,
        IReleaseDeployabilityReader releaseDeployability,
        IRunbookAggregateDataProvider runbookAggregateDataProvider = null,
        IGenericDataProvider genericDataProvider = null)
    {
        _releaseDeployability = releaseDeployability;
        _scopeFilter = scopeFilter;
        _spaceReferences = spaceReferences;
        _roleGiving = roleGiving;
        _roleGivingTransaction = roleGivingTransaction;
        _runbookAggregateDataProvider = runbookAggregateDataProvider;
        _genericDataProvider = genericDataProvider;
        _mapper = mapper;
        _repository = repository;
        _projectDataProvider = projectDataProvider;
        _processDataProvider = processDataProvider;
        _variableDataProvider = variableDataProvider;
        _channelDataProvider = channelDataProvider;
        _projectGroupDataProvider = projectGroupDataProvider;
        _environmentDataProvider = environmentDataProvider;
        _lifeCycleDataProvider = lifeCycleDataProvider;
        _progressionEvaluator = progressionEvaluator;
        _lifecycleResolver = lifecycleResolver;
        _deploymentCompletionDataProvider = deploymentCompletionDataProvider;
    }

    public Task<ProjectCreatedEvent> CreateProjectAsync(CreateProjectCommand command, CancellationToken cancellationToken)
    {
        var project = BuildProject(command);

        project.Json = PublishedProjectMarker.Keep(project.Json, storedJson: null);

        return CreateAsync(command, project, cancellationToken);
    }

    public Task<ProjectCreatedEvent> CreatePublishedProjectAsync(CreateProjectCommand command, CancellationToken cancellationToken) => CreateAsync(command, BuildProject(command), cancellationToken);

    private async Task<ProjectCreatedEvent> CreateAsync(CreateProjectCommand command, Persistence.Entities.Deployments.Project project, CancellationToken cancellationToken)
    {
        await EnsureReferencesInSpaceAsync(_spaceReferences, project.SpaceId, command.Project, null, cancellationToken).ConfigureAwait(false);

        // Commit 1: Project (need project.Id for child entities)
        await _projectDataProvider.AddProjectAsync(project, cancellationToken: cancellationToken).ConfigureAwait(false);

        var process = CreateDeploymentProcess(project);
        var variableSet = CreateVariableSet(project);
        var defaultChannel = CreateDefaultChannel(project);

        // Commit 2: child entities (single SaveChanges via last forceSave: true)
        await _processDataProvider.AddDeploymentProcessAsync(process, forceSave: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        await _variableDataProvider.AddVariableSetAsync(variableSet, forceSave: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        await _channelDataProvider.AddChannelAsync(defaultChannel, forceSave: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        // Commit 3: FK writeback (IDs now populated after flush)
        project.DeploymentProcessId = process.Id;
        project.VariableSetId = variableSet.Id;

        await _projectDataProvider.UpdateProjectAsync(project, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ProjectCreatedEvent
        {
            Data = await ToDtoAsync(project, cancellationToken).ConfigureAwait(false)
        };
    }

    public async Task<ProjectUpdatedEvent> UpdateProjectAsync(UpdateProjectCommand command, CancellationToken cancellationToken)
    {
        var project = await _projectDataProvider.GetProjectByIdAsync(command.Id, cancellationToken).ConfigureAwait(false);

        if (project == null)
            throw new DeploymentEntityNotFoundException("Project", command.Id);

        await EnsureReferencesInSpaceAsync(_spaceReferences, project.SpaceId, command.Project, project, cancellationToken).ConfigureAwait(false);

        if (!Moves(command, project)) return await SaveAsync(command, project, cancellationToken).ConfigureAwait(false);

        return await _roleGivingTransaction.RunAsync(() => MoveAsync(command, project, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static bool Moves(UpdateProjectCommand command, Persistence.Entities.Deployments.Project project) => command.Project is { } model && model.ProjectGroupId != project.ProjectGroupId;

    // Whoever holds a role on the new group reaches the project from now on.
    private async Task<ProjectUpdatedEvent> MoveAsync(UpdateProjectCommand command, Persistence.Entities.Deployments.Project project, CancellationToken cancellationToken)
    {
        await _roleGiving.EnsureMayMoveProjectAsync(project, command.Project.ProjectGroupId, cancellationToken).ConfigureAwait(false);

        return await SaveAsync(command, project, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProjectUpdatedEvent> SaveAsync(UpdateProjectCommand command, Persistence.Entities.Deployments.Project project, CancellationToken cancellationToken)
    {
        var storedJson = project.Json;
        var wasDisabled = project.IsDisabled;

        _mapper.Map(command.Project, project);

        project.Json = PublishedProjectMarker.Keep(project.Json, storedJson);
        project.IncludedLibraryVariableSetIds ??= "[]";

        if (wasDisabled && !project.IsDisabled)
            await ResetScheduledTriggerStatesAsync(project.Id, project.SpaceId, cancellationToken).ConfigureAwait(false);

        await _projectDataProvider.UpdateProjectAsync(project, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ProjectUpdatedEvent
        {
            Data = await ToDtoAsync(project, cancellationToken).ConfigureAwait(false)
        };
    }

    // Re-enabling a disabled project must not catch up schedules missed while the project was disabled.
    private async Task ResetScheduledTriggerStatesAsync(int projectId, int spaceId, CancellationToken ct)
    {
        if (_repository == null) return;

        var triggerQuery = _repository.QueryNoTracking<ProjectTrigger>(
            t => t.ProjectId == projectId && t.SpaceId == spaceId
                 && t.TriggerType == ProjectTriggerTypes.Scheduled
                 && !t.IsDisabled && !t.IsDeleted);

        if (triggerQuery == null) return;

        var triggers = await triggerQuery.ToListAsync(ct).ConfigureAwait(false);

        if (triggers.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        var triggerIds = triggers.Select(t => t.Id).ToList();
        var existingStates = await _repository.Query<ProjectTriggerState>(
                s => triggerIds.Contains(s.TriggerId) && s.SourceKey == ScheduledDeploymentTriggerHandler.ScheduleSourceKey)
            .ToListAsync(ct).ConfigureAwait(false);
        var stateByTrigger = existingStates.ToDictionary(s => s.TriggerId);

        foreach (var trigger in triggers)
        {
            DateTimeOffset? nextDueAt;
            try
            {
                var config = ScheduledDeploymentTriggerHandler.ReadConfiguration(trigger.ConfigurationJson);
                nextDueAt = new ScheduledDeploymentClock(config).Next(now);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or NotSupportedException)
            {
                continue;
            }

            var cursor = now.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

            if (stateByTrigger.TryGetValue(trigger.Id, out var state))
            {
                state.Cursor = cursor;
                state.NextDueAt = nextDueAt;
                state.LastCheckedAt = now;
                state.LastOutcome = "Schedule reset after project was re-enabled.";
            }
            else
            {
                await _repository.InsertAsync(new ProjectTriggerState
                {
                    TriggerId = trigger.Id,
                    SourceKey = ScheduledDeploymentTriggerHandler.ScheduleSourceKey,
                    Cursor = cursor,
                    NextDueAt = nextDueAt,
                    LastCheckedAt = now,
                    LastOutcome = "Schedule reset after project was re-enabled."
                }, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<ProjectDeletedEvent> DeleteProjectsAsync(DeleteProjectsCommand command, CancellationToken cancellationToken)
    {
        var requestedIds = command.Ids?.Distinct().ToList() ?? [];

        if (requestedIds.Count == 0)
        {
            return new ProjectDeletedEvent
            {
                Data = new DeleteProjectsResponseData { FailIds = [] }
            };
        }

        List<Persistence.Entities.Deployments.Project> deletedProjects = [];

        async Task DeleteProjectsCoreAsync(CancellationToken ct)
        {
            var isRelational = _repository.Database != null && _repository.Database.IsRelational();

            if (isRelational)
            {
                var requestedIdArray = requestedIds.ToArray();
                await _repository.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT id FROM project WHERE id = ANY({requestedIdArray}) ORDER BY id FOR UPDATE",
                    ct).ConfigureAwait(false);
            }

            var projects = await _projectDataProvider.GetProjectsAsync(command.Ids, ct).ConfigureAwait(false);
            deletedProjects = projects;

            if (projects.Count == 0)
                return;

            if (_runbookAggregateDataProvider != null)
            {
                var projectIds = projects.Select(p => p.Id).ToList();

                if (isRelational)
                {
                    var projectIdArray = projectIds.ToArray();
                    await _repository.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT id FROM runbook WHERE project_id = ANY({projectIdArray}) ORDER BY id FOR UPDATE",
                        ct).ConfigureAwait(false);
                }

                var ownedRunbooks = await _repository.QueryNoTracking<Runbook>(r => projectIds.Contains(r.ProjectId))
                    .OrderBy(r => r.Id)
                    .Select(r => new { r.Id, r.ProjectId, r.SpaceId })
                    .ToListAsync(ct).ConfigureAwait(false);

                if (ownedRunbooks.Count > 0)
                {
                    var runbookIds = ownedRunbooks.Select(r => r.Id).ToList();
                    var hasActiveRun = await (
                        from run in _repository.QueryNoTracking<RunbookRun>(r => runbookIds.Contains(r.RunbookId))
                        join task in _repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>()
                            on run.ServerTaskId equals task.Id
                        where TaskState.NonTerminalStates.Contains(task.State)
                        select run.Id).AnyAsync(ct).ConfigureAwait(false);

                    if (hasActiveRun)
                    {
                        throw new RunbookConflictException(
                            "runbook.active_run_exists",
                            "Cannot delete a project while one of its Runbooks has an active run.");
                    }

                    foreach (var runbook in ownedRunbooks)
                    {
                        await _runbookAggregateDataProvider
                            .DeleteAsync(runbook.Id, runbook.ProjectId, runbook.SpaceId, ct)
                            .ConfigureAwait(false);
                    }
                }
            }

            await _projectDataProvider.DeleteProjectsAsync(projects, cancellationToken: ct).ConfigureAwait(false);
        }

        if (_genericDataProvider != null)
            await _genericDataProvider.ExecuteInTransactionAsync(DeleteProjectsCoreAsync, cancellationToken).ConfigureAwait(false);
        else
            await DeleteProjectsCoreAsync(cancellationToken).ConfigureAwait(false);

        return new ProjectDeletedEvent
        {
            Data = new DeleteProjectsResponseData
            {
                FailIds = command.Ids.Except(deletedProjects.Select(p => p.Id)).ToList()
            }
        };
    }

    public async Task<GetProjectsResponse> GetProjectsAsync(GetProjectsRequest request, CancellationToken cancellationToken)
    {
        var (count, data) = await _projectDataProvider.GetProjectPagingAsync(
            request.SpaceId, request.PageIndex, request.PageSize, request.Keyword, cancellationToken).ConfigureAwait(false);

        return new GetProjectsResponse
        {
            Data = new GetProjectsResponseData
            {
                Count = count,
                Projects = await ToDtosAsync(data, cancellationToken).ConfigureAwait(false)
            }
        };
    }

    public async Task<ListProjectsResponse> ListProjectsAsync(ListProjectsRequest request, CancellationToken cancellationToken)
    {
        var page = await _projectDataProvider.GetProjectPageAsync(request.SpaceId!.Value, request.Keyword, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);

        return new ListProjectsResponse { Data = new PagedResult<ProjectDto> { Items = await ToDtosAsync(page.Items, cancellationToken).ConfigureAwait(false), TotalCount = page.TotalCount } };
    }

    public async Task<GetProjectResponse> GetProjectByIdAsync(int id, CancellationToken cancellationToken)
    {
        var project = await _projectDataProvider.GetProjectByIdAsync(id, cancellationToken).ConfigureAwait(false);

        if (project == null)
        {
            throw new DeploymentEntityNotFoundException("Project", id);
        }

        return new GetProjectResponse
        {
            Data = await ToDtoAsync(project, cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task<ProjectDto> ToDtoAsync(Persistence.Entities.Deployments.Project project, CancellationToken cancellationToken) => (await ToDtosAsync([project], cancellationToken).ConfigureAwait(false))[0];

    // Every project read carries its default channel, so a release can be planned from a project alone (or from a project a plan just created).
    private async Task<List<ProjectDto>> ToDtosAsync(IReadOnlyCollection<Persistence.Entities.Deployments.Project> projects, CancellationToken cancellationToken)
    {
        var dtos = _mapper.Map<List<ProjectDto>>(projects);
        var defaults = await _channelDataProvider.GetDefaultChannelIdsByProjectIdsAsync(dtos.Select(p => p.Id).ToList(), cancellationToken).ConfigureAwait(false);

        foreach (var dto in dtos) dto.DefaultChannelId = defaults.TryGetValue(dto.Id, out var channelId) ? channelId : null;

        return dtos;
    }

    /// <summary>
    /// A project may reference only the project group, lifecycle and library variable sets of its own space; what the stored project already
    /// references keeps saving. The save runs it, and so does a plan's preview of the save, so both refuse the same references.
    /// </summary>
    public static async Task EnsureReferencesInSpaceAsync(ISpaceReferenceValidator spaceReferences, int spaceId, CreateOrUpdateProjectModel model, Persistence.Entities.Deployments.Project stored, CancellationToken cancellationToken)
    {
        if (model == null) return;

        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.ProjectGroup, Referenced(model.ProjectGroupId), Referenced(stored?.ProjectGroupId), cancellationToken).ConfigureAwait(false);
        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Lifecycle, Referenced(model.LifecycleId), Referenced(stored?.LifecycleId), cancellationToken).ConfigureAwait(false);
        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.LibraryVariableSet, model.IncludedLibraryVariableSetIds, stored?.GetIncludedLibraryVariableSetIdList(), cancellationToken).ConfigureAwait(false);
        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Project, Referenced(model.ClonedFromProjectId), Referenced(stored?.ClonedFromProjectId), cancellationToken).ConfigureAwait(false);
    }

    // An id of zero or less is the absence of a reference (an int the body left out), not a reference to check.
    private static int[] Referenced(int? id) => id > 0 ? [id.Value] : [];

    private Persistence.Entities.Deployments.Project BuildProject(CreateProjectCommand command)
    {
        var project = _mapper.Map<Persistence.Entities.Deployments.Project>(command.Project);

        project.IncludedLibraryVariableSetIds ??= "[]";
        project.Json ??= string.Empty;

        if (string.IsNullOrWhiteSpace(project.Slug))
            project.Slug = SlugGenerator.Generate(project.Name);

        return project;
    }

    private static DeploymentProcess CreateDeploymentProcess(
        Persistence.Entities.Deployments.Project project) => new()
    {
        ProjectId = project.Id,
        Version = 1,
        SpaceId = project.SpaceId
    };

    private static VariableSet CreateVariableSet(
        Persistence.Entities.Deployments.Project project) => new()
    {
        SpaceId = project.SpaceId,
        OwnerType = VariableSetOwnerType.Project,
        OwnerId = project.Id,
        Version = 1
    };

    private static Channel CreateDefaultChannel(
        Persistence.Entities.Deployments.Project project) => new()
    {
        Name = "Default",
        ProjectId = project.Id,
        SpaceId = project.SpaceId,
        IsDefault = true,
        Slug = "default"
    };
}
