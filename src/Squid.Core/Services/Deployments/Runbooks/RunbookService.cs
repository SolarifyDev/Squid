using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Machines;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookService : IScopedDependency
{
    Task<RunbookDto> CreateRunbookAsync(
        CreateRunbookCommand command,
        CancellationToken cancellationToken = default);

    Task<RunbookDto> UpdateRunbookAsync(
        UpdateRunbookCommand command,
        CancellationToken cancellationToken = default);

    Task<RunbookDto> CopyRunbookAsync(
        CopyRunbookCommand command,
        CancellationToken cancellationToken = default);

    Task<DeleteRunbookResponseData> DeleteRunbookAsync(
        DeleteRunbookCommand command,
        CancellationToken cancellationToken = default);

    Task<RunbookPublishedSnapshotDto> PublishRunbookAsync(
        PublishRunbookCommand command,
        CancellationToken cancellationToken = default);

    Task<RunbookDto> GetRunbookAsync(
        GetRunbookRequest request,
        CancellationToken cancellationToken = default);

    Task<GetRunbooksResponseData> GetRunbooksAsync(
        GetRunbooksRequest request,
        CancellationToken cancellationToken = default);

    Task<GetRunbookRunsResponseData> GetRunsAsync(GetRunbookRunsRequest request, CancellationToken cancellationToken = default);

    Task<GetRunbookEligibleEnvironmentsResponseData> GetEligibleEnvironmentsAsync(
        GetRunbookEligibleEnvironmentsRequest request,
        CancellationToken cancellationToken = default);

    Task<RunbookRunDto> RunAsync(
        RunRunbookCommand command,
        CancellationToken cancellationToken = default);

    Task<RunbookRunSubmission> SubmitRunAsync(
        RunRunbookCommand command,
        CancellationToken cancellationToken = default);
}

public sealed record RunbookRunSubmission(RunbookRunDto Run, bool DispatchFailed = false);

public class RunbookService(
    IRunbookDataProvider runbookDataProvider,
    IRunbookAggregateDataProvider aggregateDataProvider,
    IProjectDataProvider projectDataProvider,
    IAuthorizationService authorizationService,
    ICurrentUser currentUser,
    IRunbookPublicationDataProvider publicationDataProvider,
    IEnvironmentDataProvider environmentDataProvider,
    IMachineDataProvider machineDataProvider,
    IRunbookRunDataProvider runbookRunDataProvider,
    IServerTaskDataProvider serverTaskDataProvider,
    ISquidBackgroundJobClient backgroundJobClient,
    ITransportRegistry transportRegistry = null,
    IActionHandlerRegistry actionHandlerRegistry = null,
    IGenericDataProvider genericDataProvider = null,
    IRunbookHistoryDataProvider historyDataProvider = null,
    IProjectAccessReader projectAccess = null) : IRunbookService
{
    public async Task<RunbookDto> CreateRunbookAsync(
        CreateRunbookCommand command,
        CancellationToken cancellationToken = default)
    {
        var model = command.Runbook
            ?? throw new RunbookValidationException(
                "runbook.required",
                nameof(command.Runbook),
                "Runbook input is required.");

        if (command.SpaceId is not int spaceId || spaceId <= 0)
        {
            throw new RunbookValidationException(
                "runbook.space_required",
                nameof(model.SpaceId),
                "Runbook space is required.");
        }
        if (model.SpaceId < 0 || (model.SpaceId > 0 && model.SpaceId != spaceId))
        {
            throw new RunbookValidationException(
                "runbook.space_mismatch",
                nameof(model.SpaceId),
                "Runbook space does not match the request space.");
        }
        var project = await ResolveAuthorizedProjectAsync(model.ProjectId, spaceId, Permission.RunbookEdit, cancellationToken)
            .ConfigureAwait(false);
        await EnsureEnvironmentScopeForPermissionAsync(project, [], Permission.RunbookEdit, cancellationToken).ConfigureAwait(false);
        var name = RunbookInputNormalizer.NormalizeName(model.Name);
        var description = RunbookInputNormalizer.NormalizeDescription(model.Description);
        var tags = RunbookInputNormalizer.NormalizeTags(model.Tags);

        try
        {
            var runbook = await aggregateDataProvider.CreateAsync(
                project.Id,
                project.SpaceId,
                name,
                description,
                RunbookInputNormalizer.SerializeTags(tags),
                cancellationToken).ConfigureAwait(false);

            return ToDto(runbook);
        }
        catch (Exception ex) when (RunbookDbExceptionMapper.IsNameConflict(ex))
        {
            throw new RunbookNameConflictException(name);
        }
    }

    public async Task<RunbookDto> UpdateRunbookAsync(
        UpdateRunbookCommand command,
        CancellationToken cancellationToken = default)
    {
        var model = command.Runbook
            ?? throw new RunbookValidationException(
                "runbook.required",
                nameof(command.Runbook),
                "Runbook input is required.");

        var spaceId = command.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(command.SpaceId),
                "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(command.ProjectId, spaceId, Permission.RunbookEdit, cancellationToken)
            .ConfigureAwait(false);

        var name = RunbookInputNormalizer.NormalizeName(model.Name);
        var description = RunbookInputNormalizer.NormalizeDescription(model.Description);
        var tags = RunbookInputNormalizer.NormalizeTags(model.Tags);
        var requestedAllowedEnvironmentIds = model.AllowedEnvironmentIds?.Distinct().Order().ToArray();

        async Task<RunbookDto> UpdateCoreAsync(CancellationToken ct)
        {
            List<int> lockedEnvironmentIds = null;
            if (historyDataProvider != null)
            {
                // Enforce global lock order: environment (ORDER BY id FOR SHARE) -> runbook (FOR UPDATE).
                if (requestedAllowedEnvironmentIds is { Length: > 0 })
                {
                    lockedEnvironmentIds = await historyDataProvider
                        .LockEnvironmentsAsync(requestedAllowedEnvironmentIds, spaceId, ct)
                        .ConfigureAwait(false);
                }

                if (!await historyDataProvider.LockRunbookAsync(command.Id, ct).ConfigureAwait(false))
                    throw new RunbookEntityNotFoundException("Runbook", command.Id);
            }

            var runbook = await GetOwnedRunbookForUpdateAsync(
                command.Id,
                command.ProjectId,
                spaceId,
                ct).ConfigureAwait(false);

            await EnsureEnvironmentScopeForPermissionAsync(project, runbook.AllowedEnvironmentIds ?? [], Permission.RunbookEdit, ct)
                .ConfigureAwait(false);

            var currentPolicy = runbook.RunRetentionPolicy ?? new(RunbookRunRetentionMode.Default);
            if (model.RunRetentionPolicy is { } policy && currentPolicy != policy)
            {
                RunbookRetentionService.EnsureValid(policy, nameof(model.RunRetentionPolicy));
                await EnsureCanManageRunHistoryAsync(project, ct).ConfigureAwait(false);
                runbook.RunRetentionPolicy = policy;
            }

            if (requestedAllowedEnvironmentIds != null)
            {
                await EnsureEnvironmentScopeForPermissionAsync(project, requestedAllowedEnvironmentIds, Permission.RunbookEdit, ct)
                    .ConfigureAwait(false);
                await EnsureCanChangeAllowedEnvironmentsAsync(project, runbook.AllowedEnvironmentIds, requestedAllowedEnvironmentIds, ct)
                    .ConfigureAwait(false);

                if (requestedAllowedEnvironmentIds.Length > 0)
                {
                    if (lockedEnvironmentIds != null)
                    {
                        if (lockedEnvironmentIds.Count != requestedAllowedEnvironmentIds.Length)
                            throw new RunbookValidationException("runbook.invalid_allowed_environments",
                                nameof(model.AllowedEnvironmentIds), "All allowed environments must belong to the Runbook space.");
                    }
                    else
                    {
                        var environments = await environmentDataProvider
                            .GetEnvironmentsByIdsAsync(requestedAllowedEnvironmentIds.ToList(), ct)
                            .ConfigureAwait(false);
                        if (environments.Count != requestedAllowedEnvironmentIds.Length || environments.Any(environment => environment.SpaceId != spaceId))
                            throw new RunbookValidationException("runbook.invalid_allowed_environments",
                                nameof(model.AllowedEnvironmentIds), "All allowed environments must belong to the Runbook space.");
                    }
                }

                runbook.AllowedEnvironmentIds = requestedAllowedEnvironmentIds;
            }

            var updated = await aggregateDataProvider.UpdateMetadataAsync(
                runbook,
                name,
                description,
                RunbookInputNormalizer.SerializeTags(tags),
                ct).ConfigureAwait(false);

            return ToDto(updated);
        }

        try
        {
            if (genericDataProvider != null)
                return await genericDataProvider.ExecuteInTransactionAsync(UpdateCoreAsync, cancellationToken).ConfigureAwait(false);

            return await UpdateCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (RunbookDbExceptionMapper.IsNameConflict(ex))
        {
            throw new RunbookNameConflictException(name);
        }
    }

    public async Task<RunbookDto> CopyRunbookAsync(
        CopyRunbookCommand command,
        CancellationToken cancellationToken = default)
    {
        var spaceId = command.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(command.SpaceId),
                "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(command.ProjectId, spaceId, Permission.RunbookEdit, cancellationToken)
            .ConfigureAwait(false);
        var source = await GetOwnedRunbookAsync(
            command.SourceRunbookId,
            command.ProjectId,
            spaceId,
            cancellationToken).ConfigureAwait(false);
        await EnsureEnvironmentScopeForPermissionAsync(project, source.AllowedEnvironmentIds ?? [], Permission.RunbookEdit, cancellationToken)
            .ConfigureAwait(false);
        var name = RunbookInputNormalizer.NormalizeCopyName(source.Name, command.Name);

        try
        {
            var copy = await aggregateDataProvider.CopyAsync(
                source.Id,
                command.ProjectId,
                spaceId,
                name,
                cancellationToken).ConfigureAwait(false);

            return ToDto(copy);
        }
        catch (Exception ex) when (RunbookDbExceptionMapper.IsNameConflict(ex))
        {
            throw new RunbookNameConflictException(name);
        }
    }

    public async Task<DeleteRunbookResponseData> DeleteRunbookAsync(
        DeleteRunbookCommand command,
        CancellationToken cancellationToken = default)
    {
        var spaceId = command.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(command.SpaceId),
                "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(command.ProjectId, spaceId, Permission.RunbookEdit, cancellationToken)
            .ConfigureAwait(false);
        await EnsureCanManageRunHistoryAsync(project, cancellationToken).ConfigureAwait(false);
        await aggregateDataProvider.DeleteAsync(
            command.Id, command.ProjectId, spaceId, cancellationToken).ConfigureAwait(false);

        return new DeleteRunbookResponseData { Id = command.Id };
    }

    public async Task<RunbookPublishedSnapshotDto> PublishRunbookAsync(
        PublishRunbookCommand command, CancellationToken cancellationToken = default)
    {
        var spaceId = command.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required", nameof(command.SpaceId), "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(command.ProjectId, spaceId, Permission.RunbookPublish, cancellationToken).ConfigureAwait(false);
        var runbook = await GetOwnedRunbookAsync(command.Id, command.ProjectId, spaceId, cancellationToken).ConfigureAwait(false);
        await EnsureEnvironmentScopeForPermissionAsync(project, runbook.AllowedEnvironmentIds ?? [], Permission.RunbookPublish, cancellationToken)
            .ConfigureAwait(false);

        return await publicationDataProvider.PublishAsync(
            command.Id, project.Id, project.SpaceId,
            currentUser.Id ?? CurrentUsers.InternalUser.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RunbookDto> GetRunbookAsync(
        GetRunbookRequest request,
        CancellationToken cancellationToken = default)
    {
        var spaceId = request.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(request.SpaceId),
                "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(request.ProjectId, spaceId, Permission.RunbookView, cancellationToken)
            .ConfigureAwait(false);
        var runbook = await GetOwnedRunbookAsync(
            request.Id,
            request.ProjectId,
            spaceId,
            cancellationToken).ConfigureAwait(false);

        var dto = ToDto(runbook);
        if (runbook.PublishedSnapshotId is int snapshotId)
            dto.PublishedSnapshot = await publicationDataProvider
                .GetPublishedAsync(runbook.Id, snapshotId, cancellationToken).ConfigureAwait(false);

        return dto;
    }

    public async Task<GetRunbooksResponseData> GetRunbooksAsync(
        GetRunbooksRequest request,
        CancellationToken cancellationToken = default)
    {
        var spaceId = request.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(request.SpaceId),
                "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(request.ProjectId, spaceId, Permission.RunbookView, cancellationToken)
            .ConfigureAwait(false);
        var (pageIndex, pageSize) = RunbookInputNormalizer.NormalizePaging(
            request.PageIndex,
            request.PageSize);
        var (count, runbooks) = await runbookDataProvider.GetRunbookPagingAsync(
            request.ProjectId,
            spaceId,
            pageIndex,
            pageSize,
            cancellationToken).ConfigureAwait(false);

        return new GetRunbooksResponseData
        {
            Count = count,
            Runbooks = runbooks.Select(ToDto).ToList()
        };
    }

    public async Task<GetRunbookRunsResponseData> GetRunsAsync(
        GetRunbookRunsRequest request, CancellationToken cancellationToken = default)
    {
        var spaceId = request.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required", nameof(request.SpaceId), "Runbook space is required.");
        var project = await ResolveAuthorizedProjectAsync(request.ProjectId, spaceId, Permission.RunbookView, cancellationToken).ConfigureAwait(false);
        var runbook = await GetOwnedRunbookAsync(request.Id, project.Id, spaceId, cancellationToken).ConfigureAwait(false);

        HashSet<int> allowedEnvironments = null;
        if (!currentUser.IsInternal)
        {
            var grants = await authorizationService.GetScopeGrantsAsync(new ResourceScopeRequest
            {
                UserId = currentUser.Id.Value,
                Permission = Permission.RunbookView,
                SpaceId = spaceId
            }, cancellationToken).ConfigureAwait(false);
            var projectScope = new ResourceScopeTarget(project.Id, project.ProjectGroupId);
            var access = await GetProjectAccessAsync(Permission.RunbookView, grants, projectScope, cancellationToken).ConfigureAwait(false);
            var projectGrants = grants.Where(grant => ResourceScopeRules.Allows(grant, projectScope, access)).ToList();
            if (projectGrants.All(ResourceScopeRules.IsEnvironmentRestricted))
                allowedEnvironments = projectGrants.SelectMany(grant => grant.EnvironmentIds).ToHashSet();
        }

        var (pageIndex, pageSize) = RunbookInputNormalizer.NormalizePaging(request.PageIndex, request.PageSize);
        return await runbookRunDataProvider.GetHistoryAsync(runbook, allowedEnvironments, pageIndex, pageSize, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<GetRunbookEligibleEnvironmentsResponseData> GetEligibleEnvironmentsAsync(
        GetRunbookEligibleEnvironmentsRequest request,
        CancellationToken cancellationToken = default)
    {
        var spaceId = request.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(request.SpaceId),
                "Runbook space is required.");

        var project = await ResolveAuthorizedProjectAsync(request.ProjectId, spaceId, Permission.RunbookRun, cancellationToken)
            .ConfigureAwait(false);

        var runbook = await GetOwnedRunbookAsync(
            request.Id,
            request.ProjectId,
            spaceId,
            cancellationToken).ConfigureAwait(false);

        // An unpublished draft is valid Runbook state, but it has no executable
        // version and therefore has no eligible Run Now environments.
        if (runbook.PublishedSnapshotId is not int snapshotId)
            return new GetRunbookEligibleEnvironmentsResponseData();

        var published = await publicationDataProvider
            .GetPublishedDataAsync(runbook.Id, snapshotId, cancellationToken)
            .ConfigureAwait(false);

        // The pointer is protected by a composite foreign key. Keep the query
        // fail-closed if old or manually altered data ever leaves it dangling.
        if (published?.Process == null)
            return new GetRunbookEligibleEnvironmentsResponseData();

        var environments = (await environmentDataProvider
                .GetEnvironmentPagingAsync(spaceId, cancellationToken: cancellationToken)
                .ConfigureAwait(false))
            .Item2.Where(environment => runbook.AllowsEnvironment(environment.Id)).ToList();
        if (environments.Count == 0)
            return new GetRunbookEligibleEnvironmentsResponseData();

        var grants = currentUser.IsInternal ? null : await authorizationService.GetScopeGrantsAsync(new ResourceScopeRequest
        {
            UserId = currentUser.Id.Value,
            Permission = Permission.RunbookRun,
            SpaceId = spaceId
        }, cancellationToken).ConfigureAwait(false);
        var machines = await machineDataProvider.GetMachinesInSpaceInListOrderAsync(spaceId, cancellationToken).ConfigureAwait(false);

        var projectScope = new ResourceScopeTarget(project.Id, project.ProjectGroupId);
        var access = grants == null
            ? ProjectAccessLevels.AllFollowSpace
            : await GetProjectAccessAsync(Permission.RunbookRun, grants, projectScope, cancellationToken).ConfigureAwait(false);

        var result = new GetRunbookEligibleEnvironmentsResponseData();
        foreach (var environment in environments.OrderBy(e => e.SortOrder).ThenBy(e => e.Name).ThenBy(e => e.Id))
        {
            var scope = new ResourceScopeTarget(project.Id, project.ProjectGroupId, environment.Id);
            if (grants != null && !grants.Any(grant => ResourceScopeRules.Allows(grant, scope, access)))
                continue;

            if (!IsEnvironmentEligible(published.Process, environment, machines))
                continue;

            result.Environments.Add(ToEnvironmentDto(environment));
        }

        return result;
    }

    public async Task<RunbookRunDto> RunAsync(
        RunRunbookCommand command,
        CancellationToken cancellationToken = default) =>
        (await SubmitRunAsync(command, cancellationToken).ConfigureAwait(false)).Run;

    public async Task<RunbookRunSubmission> SubmitRunAsync(
        RunRunbookCommand command,
        CancellationToken cancellationToken = default)
    {
        var spaceId = command.SpaceId
            ?? throw new RunbookValidationException(
                "runbook.space_required",
                nameof(command.SpaceId),
                "Runbook space is required.");

        var project = await ResolveAuthorizedProjectAsync(command.ProjectId, spaceId, Permission.RunbookRun, cancellationToken,
                environmentId: command.EnvironmentId)
            .ConfigureAwait(false);

        var runbook = await GetOwnedRunbookAsync(
            command.Id,
            command.ProjectId,
            spaceId,
            cancellationToken).ConfigureAwait(false);

        var initiatedBy = currentUser.Id ?? CurrentUsers.InternalUser.Id;
        if (command.IdempotencyKey is Guid key)
        {
            var existing = await runbookRunDataProvider
                .FindByIdempotencyKeyAsync(runbook.Id, initiatedBy, key, cancellationToken).ConfigureAwait(false);
            if (existing != null)
                return await ReadIdempotentRunAsync(existing, command, cancellationToken).ConfigureAwait(false);
        }

        if (runbook.PublishedSnapshotId is not int snapshotId)
        {
            throw new RunbookValidationException(
                "runbook.not_published",
                nameof(command.Id),
                "Runbook must have a published version before it can run.");
        }

        if (command.ExpectedSnapshotId is int expected && expected != snapshotId)
            throw new RunbookConflictException("runbook.snapshot_changed",
                "The published version changed. Refresh the Runbook and confirm the new version.");

        var published = await publicationDataProvider
            .GetPublishedDataAsync(runbook.Id, snapshotId, cancellationToken)
            .ConfigureAwait(false);

        if (published?.Process == null)
        {
            throw new RunbookValidationException(
                "runbook.published_snapshot_missing",
                nameof(command.Id),
                "The current published Runbook version is unavailable.");
        }

        // Revalidate the immutable payload at acceptance. This keeps the API
        // fail-closed if a snapshot was imported or altered outside the publish path.
        RunbookPublicationValidator.EnsureSupported(published.Process, actionHandlerRegistry);

        var environment = await environmentDataProvider
            .GetEnvironmentByIdAsync(command.EnvironmentId, cancellationToken)
            .ConfigureAwait(false);
        if (environment == null || environment.SpaceId != project.SpaceId)
            throw new RunbookEntityNotFoundException("Environment", command.EnvironmentId);

        if (!runbook.AllowsEnvironment(environment.Id))
            throw new RunbookValidationException("runbook.environment_not_allowed", nameof(command.EnvironmentId),
                "This environment is not allowed by the Runbook settings.");

        var machines = await machineDataProvider.GetMachinesInSpaceInListOrderAsync(spaceId, cancellationToken).ConfigureAwait(false);
        if (!IsEnvironmentEligible(published.Process, environment, machines))
        {
            throw new RunbookValidationException(
                "runbook.environment_ineligible",
                nameof(command.EnvironmentId),
                $"Environment {command.EnvironmentId} is not eligible for this Runbook version.");
        }

        var task = new Persistence.Entities.Deployments.ServerTask
        {
            Name = "Runbook",
            Description = $"Run Runbook {runbook.Name} version {published.Snapshot.Version}",
            QueueTime = DateTimeOffset.UtcNow,
            State = TaskState.Pending,
            ServerTaskType = RunbookTaskTypes.Runbook,
            SpaceId = spaceId,
            ProjectId = project.Id,
            EnvironmentId = command.EnvironmentId,
            BusinessProcessState = "Queued",
            StateOrder = 1,
            Weight = 1,
            ConcurrencyTag = $"runbook:{runbook.Id}:env-{environment.Id}",
            DataVersion = Guid.NewGuid().ToByteArray()
        };
        var run = new Persistence.Entities.Deployments.RunbookRun
        {
            RunbookId = runbook.Id,
            SnapshotId = published.Snapshot.Id,
            ProjectId = project.Id,
            SpaceId = spaceId,
            EnvironmentId = command.EnvironmentId,
            InitiatedBy = initiatedBy,
            IdempotencyKey = command.IdempotencyKey,
            Task = task
        };

        // The pair is committed before Hangfire sees the task. A worker can
        // therefore always resolve the pinned RunbookRun by ServerTaskId.
        try
        {
            run = await runbookRunDataProvider.CreateAsync(run, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (command.IdempotencyKey.HasValue && RunbookDbExceptionMapper.IsIdempotencyConflict(exception))
        {
            var existing = await runbookRunDataProvider.FindByIdempotencyKeyAsync(
                runbook.Id, initiatedBy, command.IdempotencyKey.Value, cancellationToken).ConfigureAwait(false);
            if (existing == null) throw;
            return await ReadIdempotentRunAsync(existing, command, cancellationToken).ConfigureAwait(false);
        }

        var responseState = task.State;
        var dispatchFailed = false;
        string jobId = null;
        try
        {
            jobId = backgroundJobClient.Enqueue<IRunbookTaskExecutor>(
                executor => executor.ProcessAsync(task.Id, CancellationToken.None));
            if (string.IsNullOrEmpty(jobId))
                throw new InvalidOperationException("The Runbook execution job was not accepted by the background queue.");

            await serverTaskDataProvider
                .SetJobIdAsync(task.Id, jobId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "[Runbook] Failed to enqueue execution job for task {TaskId}", task.Id);
            var markedFailed = await serverTaskDataProvider.FailPendingRunbookDispatchAsync(task.Id,
                    "Runbook execution could not be dispatched.", CancellationToken.None)
                .ConfigureAwait(false);
            var currentTask = await serverTaskDataProvider
                .GetServerTaskByIdNoTrackingAsync(task.Id, CancellationToken.None)
                .ConfigureAwait(false);
            // The bulk update bypasses EF tracking. Do not modify the tracked task.
            responseState = currentTask?.State ?? TaskState.Failed;
            dispatchFailed = markedFailed || string.IsNullOrEmpty(jobId);
        }

        return new RunbookRunSubmission(ToRunDto(run, published.Snapshot.Version, responseState), dispatchFailed);
    }

    private async Task<RunbookRunSubmission> ReadIdempotentRunAsync(RunbookRun run, RunRunbookCommand command, CancellationToken ct)
    {
        if (run.EnvironmentId != command.EnvironmentId
            || (command.ExpectedSnapshotId is int expected && run.SnapshotId != expected))
            throw new RunbookConflictException("runbook.idempotency_conflict",
                "This request key was already used with a different environment or published version.");

        var snapshot = await publicationDataProvider.GetPublishedAsync(run.RunbookId, run.SnapshotId, ct).ConfigureAwait(false)
            ?? throw new RunbookEntityNotFoundException("Runbook Snapshot", run.SnapshotId);
        return new RunbookRunSubmission(ToRunDto(run, snapshot.Version, run.Task?.State ?? TaskState.Failed), DispatchFailed: IsDispatchFailed(run.Task));
    }

    private static bool IsDispatchFailed(Persistence.Entities.Deployments.ServerTask task) =>
        task != null
        && string.Equals(task.State, TaskState.Failed, StringComparison.OrdinalIgnoreCase)
        && !task.StartTime.HasValue
        && string.IsNullOrEmpty(task.JobId);

    private static RunbookRunDto ToRunDto(RunbookRun run, int version, string state) =>
        new()
        {
            Id = run.Id,
            RunbookId = run.RunbookId,
            SnapshotId = run.SnapshotId,
            SnapshotVersion = version,
            TaskId = run.ServerTaskId,
            ProjectId = run.ProjectId,
            SpaceId = run.SpaceId,
            EnvironmentId = run.EnvironmentId,
            InitiatedBy = run.InitiatedBy,
            State = state,
            CreatedDate = run.CreatedDate
        };

    private bool IsEnvironmentEligible(DeploymentProcessSnapshotDataDto process,
        Persistence.Entities.Deployments.Environment environment,
        List<Machine> machines) =>
        RunbookTargetEligibility.IsEnvironmentEligible(
            process, environment.SpaceId, environment.Id, machines, transportRegistry, actionHandlerRegistry);

    private static EnvironmentDto ToEnvironmentDto(Persistence.Entities.Deployments.Environment environment) =>
        new()
        {
            Id = environment.Id,
            SpaceId = environment.SpaceId,
            Slug = environment.Slug,
            Name = environment.Name,
            Description = environment.Description,
            SortOrder = environment.SortOrder,
            UseGuidedFailure = environment.UseGuidedFailure,
            AllowDynamicInfrastructure = environment.AllowDynamicInfrastructure,
            IsProtected = environment.IsProtected,
            LastModifiedDate = environment.LastModifiedDate,
            LastModifiedBy = environment.LastModifiedBy
        };

    private async Task<Persistence.Entities.Deployments.Project> ResolveAuthorizedProjectAsync(
        int projectId,
        int spaceId,
        Permission permission,
        CancellationToken cancellationToken,
        int? environmentId = null)
    {
        var project = await projectDataProvider.GetProjectByIdAsync(projectId, cancellationToken)
            .ConfigureAwait(false);
        var projectGroupId = project != null && project.SpaceId == spaceId ? project.ProjectGroupId : (int?)null;

        await EnsurePermissionAsync(projectId, spaceId, permission, cancellationToken,
            environmentId: environmentId, projectGroupId: projectGroupId).ConfigureAwait(false);

        if (project == null)
        {
            throw new RunbookEntityNotFoundException("Project", projectId);
        }

        if (project.SpaceId != spaceId)
        {
            throw new RunbookEntityNotFoundException(
                "Project",
                projectId,
                "Project does not belong to the requested space.");
        }

        return project;
    }

    private async Task<Runbook> GetOwnedRunbookAsync(
        int runbookId,
        int projectId,
        int spaceId,
        CancellationToken cancellationToken)
    {
        var runbook = await runbookDataProvider.GetRunbookByIdAndProjectAsync(
            runbookId,
            projectId,
            cancellationToken).ConfigureAwait(false);

        if (runbook == null || runbook.SpaceId != spaceId)
        {
            throw new RunbookEntityNotFoundException("Runbook", runbookId);
        }

        return runbook;
    }

    private async Task<Runbook> GetOwnedRunbookForUpdateAsync(
        int runbookId,
        int projectId,
        int spaceId,
        CancellationToken cancellationToken)
    {
        var runbook = await runbookDataProvider.GetRunbookByIdAndProjectForUpdateAsync(
            runbookId,
            projectId,
            cancellationToken).ConfigureAwait(false);

        if (runbook == null || runbook.SpaceId != spaceId)
        {
            throw new RunbookEntityNotFoundException("Runbook", runbookId);
        }

        return runbook;
    }

    private async Task EnsureEnvironmentScopeForPermissionAsync(
        Persistence.Entities.Deployments.Project project, int[] allowedEnvironmentIds, Permission permission, CancellationToken ct)
    {
        if (currentUser.IsInternal) return;

        var grants = await authorizationService.GetScopeGrantsAsync(new ResourceScopeRequest
        {
            UserId = currentUser.Id.Value,
            Permission = permission,
            SpaceId = project.SpaceId
        }, ct).ConfigureAwait(false);
        var projectScope = new ResourceScopeTarget(project.Id, project.ProjectGroupId);
        var access = await GetProjectAccessAsync(permission, grants, projectScope, ct).ConfigureAwait(false);
        var allowed = allowedEnvironmentIds.Length == 0
            ? grants.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant) && ResourceScopeRules.Allows(grant, projectScope, access))
            : ResourceScopeRules.Covers(grants, allowedEnvironmentIds.Select(id => new ResourceScopeTarget(project.Id, project.ProjectGroupId, id)).ToArray(), access);

        if (!allowed)
            throw new PermissionDeniedException(permission, "Permission does not cover all environments allowed by this Runbook.");
    }

    private async Task EnsureCanChangeAllowedEnvironmentsAsync(
        Persistence.Entities.Deployments.Project project, int[] previous, int[] next, CancellationToken ct)
    {
        var changed = previous.ToHashSet();
        changed.SymmetricExceptWith(next);
        if (currentUser.IsInternal || changed.Count == 0) return;

        var grants = await authorizationService.GetScopeGrantsAsync(new ResourceScopeRequest
        {
            UserId = currentUser.Id.Value,
            Permission = Permission.RunbookEdit,
            SpaceId = project.SpaceId
        }, ct).ConfigureAwait(false);
        var projectScope = new ResourceScopeTarget(project.Id, project.ProjectGroupId);
        var access = await GetProjectAccessAsync(Permission.RunbookEdit, grants, projectScope, ct).ConfigureAwait(false);
        var allowed = previous.Length == 0 || next.Length == 0
            ? grants.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant) && ResourceScopeRules.Allows(grant, projectScope, access))
            : ResourceScopeRules.Covers(grants, changed.Select(id => new ResourceScopeTarget(project.Id, project.ProjectGroupId, id)).ToArray(), access);

        if (!allowed)
            throw new PermissionDeniedException(Permission.RunbookEdit, "Runbook edit permission does not cover the requested environment changes.");
    }

    private async Task EnsureCanManageRunHistoryAsync(Persistence.Entities.Deployments.Project project, CancellationToken ct)
    {
        if (currentUser.IsInternal) return;

        await EnsurePermissionAsync(project, Permission.RunbookEdit, ct).ConfigureAwait(false);
        var grants = await authorizationService.GetScopeGrantsAsync(new ResourceScopeRequest
        {
            UserId = currentUser.Id.Value,
            Permission = Permission.RunbookEdit,
            SpaceId = project.SpaceId
        }, ct).ConfigureAwait(false);

        var target = new ResourceScopeTarget(project.Id, project.ProjectGroupId);
        var access = await GetProjectAccessAsync(Permission.RunbookEdit, grants, target, ct).ConfigureAwait(false);
        if (!grants.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant) && ResourceScopeRules.Allows(grant, target, access)))
            throw new PermissionDeniedException(Permission.RunbookEdit, "Runbook history management requires edit access across the project's environments.");
    }

    private async Task<ProjectAccessLevels> GetProjectAccessAsync(
        Permission permission, IReadOnlyList<RoleScopeGrant> grants, ResourceScopeTarget target, CancellationToken ct)
        => projectAccess == null
            ? ProjectAccessLevels.AllFollowSpace
            : await projectAccess.GetLevelsAsync([new PermissionGrants(permission, grants)], [target], ct).ConfigureAwait(false);

    private async Task EnsurePermissionAsync(
        Persistence.Entities.Deployments.Project project,
        Permission permission,
        CancellationToken cancellationToken) =>
        await EnsurePermissionAsync(project.Id, project.SpaceId, permission, cancellationToken,
            projectGroupId: project.ProjectGroupId).ConfigureAwait(false);

    private async Task EnsurePermissionAsync(
        int projectId,
        int spaceId,
        Permission permission,
        CancellationToken cancellationToken,
        int? environmentId = null,
        int? projectGroupId = null)
    {
        if (currentUser.IsInternal)
        {
            return;
        }

        if (currentUser.Id == null)
        {
            throw new PermissionDeniedException(
                permission,
                "Authorization rejected: user identity not resolved.");
        }

        await authorizationService.EnsurePermissionAsync(
            new PermissionCheckRequest
            {
                UserId = currentUser.Id.Value,
                Permission = permission,
                SpaceId = spaceId,
                ProjectId = projectId,
                EnvironmentId = environmentId,
                ProjectGroupId = projectGroupId
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static RunbookDto ToDto(Runbook runbook)
    {
        return new RunbookDto
        {
            Id = runbook.Id,
            ProjectId = runbook.ProjectId,
            SpaceId = runbook.SpaceId,
            Name = runbook.Name,
            Description = runbook.Description,
            Tags = RunbookInputNormalizer.DeserializeTags(runbook.TagsJson),
            ProcessId = runbook.ProcessId,
            VariableSetId = runbook.VariableSetId,
            PublishedSnapshotId = runbook.PublishedSnapshotId,
            AllowedEnvironmentIds = runbook.AllowedEnvironmentIds,
            RunRetentionPolicy = runbook.RunRetentionPolicy ?? new(RunbookRunRetentionMode.Default),
            CreatedDate = runbook.CreatedDate,
            CreatedBy = runbook.CreatedBy,
            LastModifiedDate = runbook.LastModifiedDate,
            LastModifiedBy = runbook.LastModifiedBy
        };
    }
}
