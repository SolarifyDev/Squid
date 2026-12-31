using Squid.Core.Services.Events;
using Squid.Message.Models.Events;
using TaskState = Squid.Core.Services.Deployments.ServerTask.TaskState;
using TaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Security;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Events.Deployments.Release;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Response;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Deployments.Release;

public interface IReleaseService : IScopedDependency
{
    Task<ReleaseCreatedEvent> CreateReleaseAsync(CreateReleaseCommand command, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="CreateReleaseAsync(CreateReleaseCommand, CancellationToken)"/>, with how the request is worked out (publishing works out only the steps it owns).</summary>
    Task<ReleaseCreatedEvent> CreateReleaseAsync(CreateReleaseCommand command, ReleaseDraftOptions options, CancellationToken cancellationToken = default);

    Task<ReleasePreviewDto> PreviewCreateReleaseAsync(CreateReleaseCommand command, ReleaseDraftOptions options, CancellationToken cancellationToken = default);
    
    Task<ReleaseUpdatedEvent> UpdateReleaseAsync(UpdateReleaseCommand command, CancellationToken cancellationToken = default);
    
    Task DeleteReleaseAsync(DeleteReleaseCommand command, CancellationToken cancellationToken = default);
    
    Task<GetReleasesResponse> GetReleasesAsync(GetReleasesRequest request, CancellationToken cancellationToken = default);

    Task<PagedResult<ReleaseListItemDto>> ListReleasesAsync(ListReleasesRequest request, CancellationToken cancellationToken = default);
    
    Task UpdateReleaseVariableAsync(UpdateReleaseVariableCommand command, CancellationToken cancellationToken = default);

    Task<GetReleaseVariableSnapshotResponse> GetReleaseVariableSnapshotAsync(GetReleaseVariableSnapshotRequest request, CancellationToken cancellationToken = default);

    Task<GetReleaseProgressionResponse> GetReleaseProgressionAsync(GetReleaseProgressionRequest request, CancellationToken cancellationToken = default);
}

public partial class ReleaseService : IReleaseService
{
    private readonly IMapper _mapper;
    private readonly IReleaseDataProvider _releaseDataProvider;
    private readonly IReleaseSelectedPackageDataProvider _releaseSelectedPackageDataProvider;
    private readonly IDeploymentCompletionDataProvider _deploymentCompletionDataProvider;
    private readonly IDeploymentSnapshotService _deploymentSnapshotService;
    private readonly SensitiveVariableHandler _sensitiveVariables;
    private readonly IChannelVersionRuleDataProvider _channelVersionRuleDataProvider;
    private readonly IChannelVersionRuleValidator _channelVersionRuleValidator;
    private readonly ILifecycleResolver _lifecycleResolver;
    private readonly ILifecycleProgressionEvaluator _progressionEvaluator;
    private readonly ILifeCycleDataProvider _lifeCycleDataProvider;
    private readonly IEnvironmentDataProvider _environmentDataProvider;
    private readonly IRepository _repository;
    private readonly IResourceScopeFilter _scopeFilter;
    private readonly IReleaseDraftResolver _releaseDraftResolver;
    private readonly ICallerOriginAccessor _origin;
    private readonly IAgentCallContext _callContext;
    private readonly IDocumentChangeAnnotator _annotator;
    private readonly IReleasePublicValues _publicValues;

    public ReleaseService(
        IMapper mapper,
        IReleaseDataProvider releaseDataProvider,
        IReleaseSelectedPackageDataProvider releaseSelectedPackageDataProvider,
        IDeploymentCompletionDataProvider deploymentCompletionDataProvider,
        IDeploymentSnapshotService deploymentSnapshotService,
        SensitiveVariableHandler sensitiveVariables,
        IChannelVersionRuleDataProvider channelVersionRuleDataProvider,
        IChannelVersionRuleValidator channelVersionRuleValidator,
        ILifecycleResolver lifecycleResolver,
        ILifecycleProgressionEvaluator progressionEvaluator,
        ILifeCycleDataProvider lifeCycleDataProvider,
        IEnvironmentDataProvider environmentDataProvider,
        IRepository repository,
        IResourceScopeFilter scopeFilter,
        IReleaseDraftResolver releaseDraftResolver,
        ICallerOriginAccessor origin,
        IAgentCallContext callContext,
        IReleasePublicValues publicValues, IDocumentChangeAnnotator annotator = null)
    {
        _annotator = annotator;
        _origin = origin;
        _callContext = callContext;
        _publicValues = publicValues;
        _scopeFilter = scopeFilter;
        _releaseDraftResolver = releaseDraftResolver;
        _mapper = mapper;
        _releaseDataProvider = releaseDataProvider;
        _releaseSelectedPackageDataProvider = releaseSelectedPackageDataProvider;
        _deploymentCompletionDataProvider = deploymentCompletionDataProvider;
        _deploymentSnapshotService = deploymentSnapshotService;
        _sensitiveVariables = sensitiveVariables;
        _channelVersionRuleDataProvider = channelVersionRuleDataProvider;
        _channelVersionRuleValidator = channelVersionRuleValidator;
        _lifecycleResolver = lifecycleResolver;
        _progressionEvaluator = progressionEvaluator;
        _lifeCycleDataProvider = lifeCycleDataProvider;
        _environmentDataProvider = environmentDataProvider;
        _repository = repository;
    }

    public Task<ReleaseCreatedEvent> CreateReleaseAsync(CreateReleaseCommand command, CancellationToken cancellationToken = default) => CreateReleaseAsync(command, ReleaseDraftOptions.Default, cancellationToken);

    public async Task<ReleaseCreatedEvent> CreateReleaseAsync(CreateReleaseCommand command, ReleaseDraftOptions options, CancellationToken cancellationToken = default)
    {
        var draft = await _releaseDraftResolver.ResolveAsync(command, options, cancellationToken).ConfigureAwait(false);

        EnsureVersionWorkedOut(draft.Preview);
        EnsurePackagesWorkedOutForAgent(draft.Preview, IsAgentCall(command));

        var warnings = WarnUnresolvedPackages(draft.Preview);

        command = ReleaseDraftResolver.Complete(command, draft.Preview);

        var release = _mapper.Map<Persistence.Entities.Deployments.Release>(command);
        var project = draft.Project;

        await EnsureChannelRulesAsync(command, project, cancellationToken).ConfigureAwait(false);
        await EnsureVersionIsNewAsync(command, cancellationToken).ConfigureAwait(false);

        await using var held = await _publicValues.HoldConfirmedAsync(project, command, options?.AskedPackageSha256, cancellationToken).ConfigureAwait(false);

        release.SpaceId = project.SpaceId;
        
        var deploymentProcessSnapshot = await AttachSnapshotsAsync(release, command, cancellationToken).ConfigureAwait(false);

        await InsertReleaseAsync(release, command, cancellationToken).ConfigureAwait(false);

        if (command.HistoricalCreatedDate is { } historicalCreatedDate)
        {
            historicalCreatedDate = historicalCreatedDate.ToUniversalTime();
            await _repository.ExecuteUpdateAsync<ReleaseEntity>(
                    candidate => candidate.Id == release.Id,
                    setters => setters.SetProperty(candidate => candidate.CreatedDate, historicalCreatedDate),
                    cancellationToken)
                .ConfigureAwait(false);
            release.CreatedDate = historicalCreatedDate;
        }

        LogSelectedPackageActionNameComparison(release.Id, deploymentProcessSnapshot, command.SelectedPackages);

        await PersistSelectedPackagesAsync(release.Id, command.SelectedPackages, cancellationToken).ConfigureAwait(false);

        if (held != null) await held.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new ReleaseCreatedEvent
        {
            Release = _mapper.Map<ReleaseDto>(release),
            Warnings = warnings
        };
    }

    // Two requests racing for one version both pass the check before the insert; the unique index refuses the second, as the check would have.
    private async Task InsertReleaseAsync(ReleaseEntity release, CreateReleaseCommand command, CancellationToken cancellationToken)
    {
        try
        {
            await _releaseDataProvider.CreateReleaseAsync(release, forceSave: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505", ConstraintName: ReleaseVersionUniqueIndex })
        {
            throw new ReleaseDuplicateVersionException(command.ProjectId, command.ChannelId, command.Version);
        }
    }

    /// <summary>The unique index over a release's project, channel and version (001_initial_schema.sql).</summary>
    public const string ReleaseVersionUniqueIndex = "ix_release_project_channel_version";

    private async Task EnsureVersionIsNewAsync(CreateReleaseCommand command, CancellationToken cancellationToken)
    {
        var existingRelease = await _releaseDataProvider.GetReleaseByVersionAsync(command.ProjectId, command.ChannelId, command.Version, cancellationToken).ConfigureAwait(false);

        if (existingRelease != null)
            throw new ReleaseDuplicateVersionException(command.ProjectId, command.ChannelId, command.Version, existingRelease.Id);
    }

    // Returns the process snapshot it took, or null when a historical import reused the snapshots of its earlier release.
    private async Task<DeploymentProcessSnapshotDto> AttachSnapshotsAsync(ReleaseEntity release, CreateReleaseCommand command, CancellationToken cancellationToken)
    {
        if (command.IsHistoricalImport && command.HistoricalSnapshots is { } reused)
        {
            release.ProjectVariableSetSnapshotId = reused.VariableSetSnapshotId;
            release.ProjectDeploymentProcessSnapshotId = reused.DeploymentProcessSnapshotId;
            return null;
        }

        var variableSetSnapshot = await _deploymentSnapshotService.SnapshotVariableSetFromReleaseAsync(release, cancellationToken).ConfigureAwait(false);
        var deploymentProcessSnapshot = await _deploymentSnapshotService.SnapshotProcessFromReleaseAsync(release, cancellationToken).ConfigureAwait(false);

        release.ProjectVariableSetSnapshotId = variableSetSnapshot.Id;
        release.ProjectDeploymentProcessSnapshotId = deploymentProcessSnapshot.Id;

        return deploymentProcessSnapshot;
    }

    // A historical import bypasses both today's channel rules and the project's ignore-rules permission.
    private async Task EnsureChannelRulesAsync(CreateReleaseCommand command, Persistence.Entities.Deployments.Project project, CancellationToken cancellationToken)
    {
        if (command.IsHistoricalImport) return;

        if (!command.IgnoreChannelRules)
        {
            await ValidateChannelVersionRulesAsync(command.ChannelId, command.SelectedPackages, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!project.AllowIgnoreChannelRules)
            throw new ChannelRulesCannotBeIgnoredException(project.Id);
    }

    public async Task<ReleaseUpdatedEvent> UpdateReleaseAsync(UpdateReleaseCommand command, CancellationToken cancellationToken = default)
    {
        if (command.Release == null)
            throw new ArgumentException("Release cannot be null", nameof(command.Release));

        var release = await _releaseDataProvider.GetReleaseByIdAsync(command.Id, cancellationToken).ConfigureAwait(false);

        if (release == null)
            throw new ReleaseNotFoundException(command.Id);

        _mapper.Map(command.Release, release);

        await _releaseDataProvider.UpdateReleaseAsync(release, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ReleaseUpdatedEvent
        {
            Release = _mapper.Map<ReleaseDto>(release)
        };
    }

    public async Task DeleteReleaseAsync(DeleteReleaseCommand command, CancellationToken cancellationToken = default)
    {
        var release = await _releaseDataProvider.GetReleaseByIdAsync(command.ReleaseId, cancellationToken).ConfigureAwait(false);

        if (release == null)
            throw new ReleaseNotFoundException(command.ReleaseId);

        if (!command.DeleteDeployments && await _repository.AnyAsync<Deployment>(d => d.ReleaseId == release.Id, cancellationToken).ConfigureAwait(false))
            throw new ReleaseHasDeploymentsException(release.Id);

        await using var transaction = await _repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Holds the row (FOR UPDATE) for the whole delete, so two deletes of the same release queue here: the one that loses finds the
        // row gone and answers not found, instead of deleting nothing and reporting success.
        var locked = await _repository.SqlQueryRawAsync<int>("SELECT 1 FROM release WHERE id = {0} FOR UPDATE", release.Id).ConfigureAwait(false);

        if (locked.Count == 0)
            throw new ReleaseNotFoundException(release.Id);

        var deployments = await _repository.QueryNoTracking<Deployment>(d => d.ReleaseId == release.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (command.ExpectedDeploymentCount is int expected && deployments.Count != expected)
            throw new ReleaseHasDeploymentsException(release.Id, "Deployment history changed. Refresh the release and confirm again.");

        if (deployments.Count > 0)
        {
            if (!command.DeleteDeployments)
                throw new ReleaseHasDeploymentsException(release.Id);

            await DeleteDeploymentHistoryAsync(release, deployments, cancellationToken).ConfigureAwait(false);
        }

        await _repository.ExecuteDeleteAsync<ReleaseSelectedPackage>(p => p.ReleaseId == release.Id, cancellationToken).ConfigureAwait(false);

        if (_annotator == null)
            throw new InvalidOperationException("Release deletion requires document auditing.");

        _annotator.RequireDeletionAudit(release, [
            new DocumentFieldChange { Field = "DeploymentCount", OldValue = deployments.Count.ToString(), NewValue = "0" },
            new DocumentFieldChange { Field = "DeploymentIds", OldValue = string.Join(",", deployments.Select(d => d.Id).Order()) },
            new DocumentFieldChange { Field = "EnvironmentIds", OldValue = string.Join(",", deployments.Select(d => d.EnvironmentId).Distinct().Order()) }
        ]);
        await _releaseDataProvider.DeleteReleaseAsync(release, forceSave: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        var processIds = deployments.Select(d => d.ProcessSnapshotId ?? 0).Append(release.ProjectDeploymentProcessSnapshotId).Where(id => id > 0).Distinct().ToList();
        var variableIds = deployments.Select(d => d.VariableSetSnapshotId ?? 0).Append(release.ProjectVariableSetSnapshotId).Where(id => id > 0).Distinct().ToList();
        var releases = _repository.QueryNoTracking<ReleaseEntity>();
        var remaining = _repository.QueryNoTracking<Deployment>();
        if (processIds.Count > 0)
            await _repository.ExecuteDeleteAsync<DeploymentProcessSnapshot>(s => processIds.Contains(s.Id)
                && !releases.Any(r => r.ProjectDeploymentProcessSnapshotId == s.Id)
                && !remaining.Any(d => d.ProcessSnapshotId == s.Id), cancellationToken).ConfigureAwait(false);
        if (variableIds.Count > 0)
            await _repository.ExecuteDeleteAsync<VariableSetSnapshot>(s => variableIds.Contains(s.Id)
                && !releases.Any(r => r.ProjectVariableSetSnapshotId == s.Id)
                && !remaining.Any(d => d.VariableSetSnapshotId == s.Id), cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteDeploymentHistoryAsync(ReleaseEntity release, List<Deployment> deployments, CancellationToken ct)
    {
        var taskIds = deployments.Where(d => d.TaskId.HasValue).Select(d => d.TaskId.Value).Distinct().ToList();
        var tasks = await _repository.QueryNoTracking<TaskEntity>(t => taskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.State }).ToListAsync(ct).ConfigureAwait(false);
        var active = tasks.FirstOrDefault(t => !TaskState.IsTerminal(t.State));
        if (active != null)
            throw new ReleaseHasDeploymentsException(release.Id, $"Deployment task {active.Id} is {active.State}. Wait for it to finish before deleting this release.");

        var environmentIds = deployments.Select(d => d.EnvironmentId).Distinct().OrderBy(id => id).ToList();
        var successes = from completion in _repository.QueryNoTracking<DeploymentCompletion>(c => c.State == TaskState.Success)
                        join deployment in _repository.QueryNoTracking<Deployment>() on completion.DeploymentId equals deployment.Id
                        where deployment.ProjectId == release.ProjectId && environmentIds.Contains(deployment.EnvironmentId)
                        select new { deployment.EnvironmentId, deployment.ReleaseId, completion.CompletedTime, completion.Id };
        var current = await successes.GroupBy(x => x.EnvironmentId)
            .Select(g => g.OrderByDescending(x => x.CompletedTime).ThenByDescending(x => x.Id).First())
            .ToListAsync(ct).ConfigureAwait(false);
        if (current.Any(x => x.ReleaseId == release.Id))
            throw new ReleaseHasDeploymentsException(release.Id, "This release is still in use. Deploy another version to each affected environment first.");

        var ids = deployments.Select(d => d.Id).ToList();
        await DeploymentHistoryCleanup.DeleteTasksAsync(_repository, taskIds, ct).ConfigureAwait(false);
        await _repository.ExecuteDeleteAsync<DeploymentCompletion>(c => ids.Contains(c.DeploymentId), ct).ConfigureAwait(false);
        await _repository.ExecuteDeleteAsync<Deployment>(d => ids.Contains(d.Id), ct).ConfigureAwait(false);
    }

    public async Task<GetReleasesResponse> GetReleasesAsync(GetReleasesRequest request, CancellationToken cancellationToken = default)
    {
        var (count, releases) = await _releaseDataProvider.GetReleasesAsync(request.PageIndex, request.PageSize, request.ProjectId, request.ChannelId, cancellationToken).ConfigureAwait(false);

        var currentDeployedReleaseIds = await GetCurrentDeployedReleaseIdsAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);

        var releaseDtos = _mapper.Map<List<ReleaseDto>>(releases);

        await EnrichSelectedPackagesAsync(releaseDtos, releases, cancellationToken).ConfigureAwait(false);

        return new GetReleasesResponse
        {
            Data = new GetReleasesResponseData
            {
                Count = count,
                Releases = releaseDtos,
                CurrentDeployedReleaseIds = currentDeployedReleaseIds
            }
        };
    }

    public async Task<PagedResult<ReleaseListItemDto>> ListReleasesAsync(ListReleasesRequest request, CancellationToken cancellationToken = default)
    {
        var page = await _releaseDataProvider.GetReleasePageAsync(request, cancellationToken).ConfigureAwait(false);
        var currentDeployedReleaseIds = await GetCurrentDeployedReleaseIdsAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);

        var items = _mapper.Map<List<ReleaseListItemDto>>(page.Items);

        await EnrichSelectedPackagesAsync(items.Cast<ReleaseDto>().ToList(), page.Items, cancellationToken).ConfigureAwait(false);

        MarkCurrentlyDeployed(items, currentDeployedReleaseIds);

        return new PagedResult<ReleaseListItemDto> { Items = items, TotalCount = page.TotalCount };
    }

    private static void MarkCurrentlyDeployed(List<ReleaseListItemDto> items, List<int> currentDeployedReleaseIds)
    {
        foreach (var item in items) item.IsCurrentlyDeployed = currentDeployedReleaseIds.Contains(item.Id);
    }

    private async Task EnrichSelectedPackagesAsync(List<ReleaseDto> dtos, List<Persistence.Entities.Deployments.Release> releases, CancellationToken ct)
    {
        var releaseIds = releases.Select(r => r.Id).ToList();

        if (releaseIds.Count == 0) return;

        var allPackages = await _releaseSelectedPackageDataProvider.GetByReleaseIdsAsync(releaseIds, ct).ConfigureAwait(false);

        var packagesByRelease = allPackages.GroupBy(p => p.ReleaseId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var dto in dtos)
        {
            if (!packagesByRelease.TryGetValue(dto.Id, out var packages)) continue;

            dto.SelectedPackages = packages.Select(p => new SelectedPackageDto
            {
                ActionName = p.ActionName,
                PackageReferenceName = p.PackageReferenceName,
                Version = p.Version
            }).ToList();
        }
    }

    public async Task UpdateReleaseVariableAsync(UpdateReleaseVariableCommand command, CancellationToken cancellationToken = default)
    {
        var release = await _releaseDataProvider.GetReleaseByIdAsync(command.ReleaseId, cancellationToken).ConfigureAwait(false);

        if (release == null)
            throw new ReleaseNotFoundException(command.ReleaseId);
        
        var variableSetSnapshot = await _deploymentSnapshotService
            .SnapshotVariableSetFromReleaseAsync(release, cancellationToken).ConfigureAwait(false);
        
        release.ProjectVariableSetSnapshotId = variableSetSnapshot.Id;
        
        await _releaseDataProvider.UpdateReleaseAsync(release, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<GetReleaseVariableSnapshotResponse> GetReleaseVariableSnapshotAsync(GetReleaseVariableSnapshotRequest request, CancellationToken cancellationToken = default)
    {
        var release = await _releaseDataProvider.GetReleaseByIdAsync(request.ReleaseId, cancellationToken).ConfigureAwait(false);

        if (release == null)
            throw new ReleaseNotFoundException(request.ReleaseId);

        var snapshot = await _deploymentSnapshotService.LoadVariableSetSnapshotAsync(release.ProjectVariableSetSnapshotId, cancellationToken).ConfigureAwait(false);

        snapshot.Data.Variables = _sensitiveVariables.MaskSensitiveValues(snapshot.Data.Variables);

        return new GetReleaseVariableSnapshotResponse
        {
            Data = new GetReleaseVariableSnapshotResponseData
            {
                VariableSnapshot = snapshot
            }
        };
    }

    private async Task PersistSelectedPackagesAsync(
        int releaseId, List<CreateReleaseSelectedPackageDto> selectedPackages, CancellationToken ct)
    {
        if (selectedPackages == null || selectedPackages.Count == 0) return;

        var validPackages = selectedPackages
            .Where(sp => !string.IsNullOrWhiteSpace(sp.ActionName))
            .ToList();

        foreach (var sp in validPackages)
        {
            if (string.IsNullOrWhiteSpace(sp.Version))
                throw new InvalidOperationException(
                    $"Package version is required for action '{sp.ActionName}' package '{sp.PackageReferenceName}'.");
        }

        var entities = validPackages
            .Select(sp => new ReleaseSelectedPackage
            {
                ReleaseId = releaseId,
                ActionName = sp.ActionName,
                FeedId = sp.FeedId,
                PackageReferenceName = sp.PackageReferenceName ?? string.Empty,
                Version = sp.Version ?? string.Empty
            })
            .ToList();

        if (entities.Count == 0) return;

        Log.Information(
            "[Release] Persisting selected packages for release {ReleaseId}: {SelectedPackages}",
            releaseId,
            entities.Select(p => new
            {
                p.ActionName,
                p.PackageReferenceName,
                p.Version,
                p.FeedId
            }).ToList());

        await _releaseSelectedPackageDataProvider.InsertAllAsync(entities, ct).ConfigureAwait(false);
    }

    private static void LogSelectedPackageActionNameComparison(
        int releaseId,
        DeploymentProcessSnapshotDto deploymentProcessSnapshot,
        List<CreateReleaseSelectedPackageDto> selectedPackages)
    {
        if (deploymentProcessSnapshot?.Data?.StepSnapshots == null)
            return;

        var windowsServiceActions = deploymentProcessSnapshot.Data.StepSnapshots
            .SelectMany(step => step.ActionSnapshots.Select(action => new
            {
                StepName = step.Name,
                action.Name,
                action.ActionType
            }))
            .Where(action => string.Equals(
                action.ActionType,
                SpecialVariables.ActionTypes.DeployWindowsService,
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (windowsServiceActions.Count == 0) return;

        var selectedPackageActionNames = (selectedPackages ?? new List<CreateReleaseSelectedPackageDto>())
            .Select(package => package.ActionName)
            .Where(actionName => !string.IsNullOrWhiteSpace(actionName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Log.Information(
            "[Release] Windows Service action/package action-name comparison for release {ReleaseId}: SnapshotActions={SnapshotActions}; SelectedPackageActionNames={SelectedPackageActionNames}",
            releaseId,
            windowsServiceActions,
            selectedPackageActionNames);
    }

    private async Task ValidateChannelVersionRulesAsync(int channelId, List<CreateReleaseSelectedPackageDto> selectedPackages, CancellationToken ct)
    {
        if (selectedPackages == null || selectedPackages.Count == 0) return;

        var rules = await _channelVersionRuleDataProvider.GetRulesByChannelIdAsync(channelId, ct).ConfigureAwait(false);
        if (rules.Count == 0) return;

        var packages = selectedPackages
            .Where(sp => !string.IsNullOrWhiteSpace(sp.ActionName) && !string.IsNullOrWhiteSpace(sp.Version))
            .Select(sp => new SelectedPackageInfo(sp.ActionName, sp.Version))
            .ToList();

        var violations = _channelVersionRuleValidator.Validate(rules, packages);

        if (violations.Count > 0)
            throw new ReleaseVersionRuleViolationException(channelId, violations);
    }

    private async Task<List<int>> GetCurrentDeployedReleaseIdsAsync(int? projectId, CancellationToken cancellationToken)
    {
        try
        {
            var completions = await _deploymentCompletionDataProvider
                .GetLatestSuccessfulCompletionsAsync(projectId, cancellationToken).ConfigureAwait(false);

            if (completions.Count == 0) return new List<int>();

            var deploymentIds = completions.Select(c => c.DeploymentId).Distinct().ToList();

            var releaseIds = await _releaseDataProvider
                .GetReleaseIdsByDeploymentIdsAsync(deploymentIds, cancellationToken).ConfigureAwait(false);

            Log.Information("Found {Count} currently deployed releases for project {ProjectId}", releaseIds.Count, projectId);

            return releaseIds;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to get current deployed release IDs for project {ProjectId}", projectId);
            return new List<int>();
        }
    }
}
