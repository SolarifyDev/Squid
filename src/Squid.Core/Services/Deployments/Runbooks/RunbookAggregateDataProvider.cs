using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Security;
using Squid.Message.Enums;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;

namespace Squid.Core.Services.Deployments.Runbooks;

public interface IRunbookAggregateDataProvider : IScopedDependency
{
    Task<Runbook> CreateAsync(
        int projectId,
        int spaceId,
        string name,
        string description,
        string tagsJson,
        CancellationToken cancellationToken = default);

    Task<Runbook> UpdateMetadataAsync(
        Runbook runbook,
        string name,
        string description,
        string tagsJson,
        CancellationToken cancellationToken = default);

    Task<Runbook> CopyAsync(
        int sourceRunbookId,
        int projectId,
        int spaceId,
        string name,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(
        int runbookId,
        int projectId,
        int spaceId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Test seam for proving the aggregate transaction rolls back at each business
/// save boundary. Production leaves the default no-op implementation in place.
/// </summary>
public enum RunbookAggregateCreateStage
{
    ProcessInserted,
    VariableSetInserted,
    RunbookInserted
}

public enum RunbookAggregateCopyStage
{
    ProcessInserted,
    VariableSetInserted,
    StepsInserted,
    StepPropertiesInserted,
    ActionsInserted,
    ActionPropertiesInserted,
    ActionScopesInserted,
    RunbookInserted
}

public interface IRunbookAggregateWriteObserver
{
    Task AfterCreateStageAsync(
        RunbookAggregateCreateStage stage,
        int runbookId,
        int processId,
        int variableSetId,
        CancellationToken cancellationToken = default);

    Task AfterCopyStageAsync(
        RunbookAggregateCopyStage stage,
        int runbookId,
        int processId,
        int variableSetId,
        CancellationToken cancellationToken = default);

    Task BeforeBusinessSaveAsync(
        RunbookAggregateCreateStage stage,
        CancellationToken cancellationToken = default);
}

public class RunbookAggregateDataProvider(
    SquidDbContext dbContext,
    IRepository repository,
    IUnitOfWork unitOfWork,
    IGenericDataProvider genericDataProvider,
    Lazy<IVariableEncryptionService> encryption,
    IRunbookHistoryDataProvider history,
    IRunbookAggregateWriteObserver writeObserver = null) : IRunbookAggregateDataProvider
{
    public async Task<Runbook> CreateAsync(
        int projectId,
        int spaceId,
        string name,
        string description,
        string tagsJson,
        CancellationToken cancellationToken = default)
    {
        return await genericDataProvider.ExecuteInTransactionAsync(async ct =>
        {
            await LockParentProjectAndSpaceAsync(projectId, spaceId, ct).ConfigureAwait(false);

            var (runbookId, processId, variableSetId) = await ReserveAggregateIdsAsync(ct).ConfigureAwait(false);

            var process = new DeploymentProcess
            {
                Id = processId,
                ProjectId = projectId,
                SpaceId = spaceId,
                Version = 1,
                ProcessKind = DeploymentProcessKind.Runbook,
                OwnerId = runbookId
            };

            var variableSet = new VariableSet
            {
                Id = variableSetId,
                SpaceId = spaceId,
                Name = name,
                OwnerType = VariableSetOwnerType.Runbook,
                OwnerId = runbookId,
                Version = 1,
                RelatedDocumentIds = "[]"
            };

            var runbook = new Runbook
            {
                Id = runbookId,
                ProjectId = projectId,
                SpaceId = spaceId,
                Name = name,
                Description = description,
                TagsJson = tagsJson,
                ProcessId = processId,
                VariableSetId = variableSetId
            };

            await repository.InsertAsync(process, ct).ConfigureAwait(false);
            if (writeObserver != null)
            {
                await writeObserver.AfterCreateStageAsync(
                    RunbookAggregateCreateStage.ProcessInserted,
                    runbookId,
                    processId,
                    variableSetId,
                    ct).ConfigureAwait(false);
            }

            await repository.InsertAsync(variableSet, ct).ConfigureAwait(false);
            if (writeObserver != null)
            {
                await writeObserver.AfterCreateStageAsync(
                    RunbookAggregateCreateStage.VariableSetInserted,
                    runbookId,
                    processId,
                    variableSetId,
                    ct).ConfigureAwait(false);
            }

            await repository.InsertAsync(runbook, ct).ConfigureAwait(false);
            if (writeObserver != null)
            {
                await writeObserver.AfterCreateStageAsync(
                    RunbookAggregateCreateStage.RunbookInserted,
                    runbookId,
                    processId,
                    variableSetId,
                    ct).ConfigureAwait(false);
            }

            if (writeObserver != null)
            {
                await writeObserver.BeforeBusinessSaveAsync(
                    RunbookAggregateCreateStage.RunbookInserted,
                    ct).ConfigureAwait(false);
            }

            return runbook;
        },
        cancellationToken).ConfigureAwait(false);
    }

    public async Task<Runbook> UpdateMetadataAsync(
        Runbook runbook,
        string name,
        string description,
        string tagsJson,
        CancellationToken cancellationToken = default)
    {
        runbook.Name = name;
        runbook.Description = description;
        runbook.TagsJson = tagsJson;

        // The service supplies a tracked Runbook. Save only the changed metadata
        // so a concurrent publication cannot be overwritten by a stale pointer.
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return runbook;
    }

    public async Task<Runbook> CopyAsync(
        int sourceRunbookId,
        int projectId,
        int spaceId,
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await genericDataProvider.ExecuteInTransactionAsync(
                ct => CopyInTransactionAsync(sourceRunbookId, projectId, spaceId, name, ct),
                System.Data.IsolationLevel.RepeatableRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSerializationFailure(ex))
        {
            throw new RunbookConflictException(
                "runbook.copy_conflict",
                "The source Runbook or its environments changed while copying. Refresh and try again.");
        }
    }

    private async Task<Runbook> CopyInTransactionAsync(
        int sourceRunbookId,
        int projectId,
        int spaceId,
        string name,
        CancellationToken ct)
    {
        // Enforce global lock order: space (FOR SHARE) -> project (FOR SHARE) -> environment (ORDER BY id FOR SHARE) -> runbook (FOR SHARE).
        await LockParentProjectAndSpaceAsync(projectId, spaceId, ct).ConfigureAwait(false);

        var source = await GetOwnedAggregateAsync(sourceRunbookId, projectId, spaceId, ct, asNoTracking: true)
            .ConfigureAwait(false);

        var allowedEnvironmentIds = source.Runbook.AllowedEnvironmentIds.Distinct().Order().ToArray();
        if (allowedEnvironmentIds.Length > 0)
        {
            var lockedEnvironmentIds = await history
                .LockEnvironmentsAsync(allowedEnvironmentIds, spaceId, ct)
                .ConfigureAwait(false);
            if (lockedEnvironmentIds.Count != allowedEnvironmentIds.Length)
            {
                throw new RunbookValidationException(
                    "runbook.invalid_allowed_environments",
                    nameof(Runbook.AllowedEnvironmentIds),
                    "All allowed environments must belong to the Runbook space.");
            }
        }

        if (!await history.LockRunbookForRunAsync(sourceRunbookId, ct).ConfigureAwait(false))
            throw new RunbookEntityNotFoundException("Runbook", sourceRunbookId);

        var sourceSteps = await repository.QueryNoTracking<DeploymentStep>()
                .Where(s => s.ProcessId == source.Process.Id)
                .OrderBy(s => s.StepOrder)
                .ThenBy(s => s.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var sourceStepIds = sourceSteps.Select(s => s.Id).ToList();
            var sourceStepProperties = sourceStepIds.Count == 0
                ? []
                : await repository.QueryNoTracking<DeploymentStepProperty>()
                    .Where(p => sourceStepIds.Contains(p.StepId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            var sourceActions = sourceStepIds.Count == 0
                ? []
                : await repository.QueryNoTracking<DeploymentAction>()
                    .Where(a => sourceStepIds.Contains(a.StepId))
                    .OrderBy(a => a.StepId)
                    .ThenBy(a => a.ActionOrder)
                    .ThenBy(a => a.Id)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            var sourceActionIds = sourceActions.Select(a => a.Id).ToList();
            var stepIdMap = await ReserveIdMapAsync<DeploymentStep>(sourceStepIds, ct).ConfigureAwait(false);
            var actionIdMap = await ReserveIdMapAsync<DeploymentAction>(sourceActionIds, ct).ConfigureAwait(false);

            var sourceActionProperties = sourceActionIds.Count == 0
                ? []
                : await repository.QueryNoTracking<DeploymentActionProperty>()
                    .Where(p => sourceActionIds.Contains(p.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var sourceActionEnvironments = sourceActionIds.Count == 0
                ? []
                : await repository.QueryNoTracking<ActionEnvironment>()
                    .Where(s => sourceActionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var sourceActionExcludedEnvironments = sourceActionIds.Count == 0
                ? []
                : await repository.QueryNoTracking<ActionExcludedEnvironment>()
                    .Where(s => sourceActionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var sourceActionChannels = sourceActionIds.Count == 0
                ? []
                : await repository.QueryNoTracking<ActionChannel>()
                    .Where(s => sourceActionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var sourceActionMachineRoles = sourceActionIds.Count == 0
                ? []
                : await repository.QueryNoTracking<ActionMachineRole>()
                    .Where(s => sourceActionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            var (runbookId, processId, variableSetId) = await ReserveAggregateIdsAsync(ct)
                .ConfigureAwait(false);

            var process = new DeploymentProcess
            {
                Id = processId,
                ProjectId = projectId,
                SpaceId = spaceId,
                Version = 1,
                ProcessKind = DeploymentProcessKind.Runbook,
                OwnerId = runbookId
            };

            var variableSet = new VariableSet
            {
                Id = variableSetId,
                SpaceId = spaceId,
                Name = name,
                OwnerType = VariableSetOwnerType.Runbook,
                OwnerId = runbookId,
                Version = 1,
                RelatedDocumentIds = source.VariableSet.RelatedDocumentIds
            };

            var copiedSteps = sourceSteps.Select(s => new DeploymentStep
            {
                Id = stepIdMap[s.Id],
                ProcessId = processId,
                StepOrder = s.StepOrder,
                Name = s.Name,
                StepType = s.StepType,
                Condition = s.Condition,
                StartTrigger = s.StartTrigger,
                PackageRequirement = s.PackageRequirement,
                IsDisabled = s.IsDisabled,
                IsRequired = s.IsRequired
            }).ToList();

            var copiedStepProperties = sourceStepProperties.Select(p => new DeploymentStepProperty
            {
                StepId = stepIdMap[p.StepId],
                PropertyName = p.PropertyName,
                PropertyValue = p.PropertyValue
            }).ToList();

            var copiedActions = sourceActions.Select(a => new DeploymentAction
            {
                Id = actionIdMap[a.Id],
                StepId = stepIdMap[a.StepId],
                ActionOrder = a.ActionOrder,
                Name = a.Name,
                ActionType = a.ActionType,
                WorkerPoolId = a.WorkerPoolId,
                FeedId = a.FeedId,
                PackageId = a.PackageId,
                IsDisabled = a.IsDisabled,
                IsRequired = a.IsRequired,
                CanBeUsedForProjectVersioning = a.CanBeUsedForProjectVersioning
            }).ToList();

            var copiedActionProperties = sourceActionProperties.Select(p => new DeploymentActionProperty
            {
                ActionId = actionIdMap[p.ActionId],
                PropertyName = p.PropertyName,
                PropertyValue = p.PropertyValue
            }).ToList();
            var copiedActionEnvironments = sourceActionEnvironments.Select(s => new ActionEnvironment
            {
                ActionId = actionIdMap[s.ActionId],
                EnvironmentId = s.EnvironmentId
            }).ToList();
            var copiedActionExcludedEnvironments = sourceActionExcludedEnvironments
                .Select(s => new ActionExcludedEnvironment
                {
                    ActionId = actionIdMap[s.ActionId],
                    EnvironmentId = s.EnvironmentId
                }).ToList();
            var copiedActionChannels = sourceActionChannels.Select(s => new ActionChannel
            {
                ActionId = actionIdMap[s.ActionId],
                ChannelId = s.ChannelId
            }).ToList();
            var copiedActionMachineRoles = sourceActionMachineRoles.Select(s => new ActionMachineRole
            {
                ActionId = actionIdMap[s.ActionId],
                MachineRole = s.MachineRole
            }).ToList();

            var runbook = new Runbook
            {
                Id = runbookId,
                ProjectId = projectId,
                SpaceId = spaceId,
                Name = name,
                Description = source.Runbook.Description,
                TagsJson = source.Runbook.TagsJson,
                AllowedEnvironmentIds = allowedEnvironmentIds,
                RunRetentionPolicy = source.Runbook.RunRetentionPolicy,
                ProcessId = processId,
                VariableSetId = variableSetId
            };

            await repository.InsertAsync(process, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.ProcessInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);

            await repository.InsertAsync(variableSet, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.VariableSetInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);
            await CopyVariablesAsync(source.VariableSet.Id, variableSetId, ct).ConfigureAwait(false);

            await InsertIfAnyAsync(copiedSteps, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.StepsInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);

            await InsertIfAnyAsync(copiedStepProperties, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.StepPropertiesInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);

            await InsertIfAnyAsync(copiedActions, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.ActionsInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);

            await InsertIfAnyAsync(copiedActionProperties, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.ActionPropertiesInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);

            await InsertIfAnyAsync(copiedActionEnvironments, ct).ConfigureAwait(false);
            await InsertIfAnyAsync(copiedActionExcludedEnvironments, ct).ConfigureAwait(false);
            await InsertIfAnyAsync(copiedActionChannels, ct).ConfigureAwait(false);
            await InsertIfAnyAsync(copiedActionMachineRoles, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.ActionScopesInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);

            await repository.InsertAsync(runbook, ct).ConfigureAwait(false);
            await NotifyCopyAsync(RunbookAggregateCopyStage.RunbookInserted, runbookId, processId, variableSetId, ct)
                .ConfigureAwait(false);
            return runbook;
    }

    private static bool IsSerializationFailure(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
                return true;
        }

        return false;
    }

    private async Task CopyVariablesAsync(int sourceSetId, int targetSetId, CancellationToken ct)
    {
        var variables = await repository.QueryNoTracking<Variable>(v => v.VariableSetId == sourceSetId).ToListAsync(ct).ConfigureAwait(false);
        if (variables.Count == 0) return;

        var ids = await ReserveIdMapAsync<Variable>(variables.Select(v => v.Id).ToList(), ct).ConfigureAwait(false);
        var sourceIds = ids.Keys.ToList();
        var scopes = await repository.QueryNoTracking<VariableScope>(s => sourceIds.Contains(s.VariableId)).ToListAsync(ct).ConfigureAwait(false);

        foreach (var variable in variables)
        {
            variable.Id = ids[variable.Id];
            variable.VariableSetId = targetSetId;
            if (variable.IsSensitive && !string.IsNullOrEmpty(variable.Value))
            {
                var plainText = encryption.Value.Decrypt(variable.Value, new EncryptionContext(EncryptionPurposes.Variable, sourceSetId));
                variable.Value = encryption.Value.Encrypt(plainText, new EncryptionContext(EncryptionPurposes.Variable, targetSetId));
            }
        }

        await repository.InsertAllAsync(variables, ct).ConfigureAwait(false);
        await InsertIfAnyAsync(scopes.Select(scope => new VariableScope
        {
            VariableId = ids[scope.VariableId],
            ScopeType = scope.ScopeType,
            ScopeValue = scope.ScopeValue
        }).ToList(), ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(
        int runbookId,
        int projectId,
        int spaceId,
        CancellationToken cancellationToken = default)
    {
        await genericDataProvider.ExecuteInTransactionAsync(async ct =>
        {
            if (!await history.LockRunbookAsync(runbookId, ct).ConfigureAwait(false))
                throw new RunbookEntityNotFoundException("Runbook", runbookId);

            var aggregate = await GetOwnedAggregateAsync(runbookId, projectId, spaceId, ct)
                .ConfigureAwait(false);

            await history.DeleteAllHistoryAsync(aggregate.Runbook, ct).ConfigureAwait(false);

            var variables = await repository.Query<Variable>()
                .Where(v => v.VariableSetId == aggregate.Runbook.VariableSetId)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var variableIds = variables.Select(v => v.Id).ToList();
            var variableScopes = variableIds.Count == 0
                ? []
                : await repository.Query<VariableScope>()
                    .Where(s => variableIds.Contains(s.VariableId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            var steps = await repository.Query<DeploymentStep>()
                .Where(s => s.ProcessId == aggregate.Process.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var stepIds = steps.Select(s => s.Id).ToList();
            var stepProperties = stepIds.Count == 0
                ? []
                : await repository.Query<DeploymentStepProperty>()
                    .Where(p => stepIds.Contains(p.StepId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            var actions = stepIds.Count == 0
                ? []
                : await repository.Query<DeploymentAction>()
                    .Where(a => stepIds.Contains(a.StepId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var actionIds = actions.Select(a => a.Id).ToList();
            var actionProperties = actionIds.Count == 0
                ? []
                : await repository.Query<DeploymentActionProperty>()
                    .Where(p => actionIds.Contains(p.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var actionEnvironments = actionIds.Count == 0
                ? []
                : await repository.Query<ActionEnvironment>()
                    .Where(s => actionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var actionExcludedEnvironments = actionIds.Count == 0
                ? []
                : await repository.Query<ActionExcludedEnvironment>()
                    .Where(s => actionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var actionChannels = actionIds.Count == 0
                ? []
                : await repository.Query<ActionChannel>()
                    .Where(s => actionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            var actionMachineRoles = actionIds.Count == 0
                ? []
                : await repository.Query<ActionMachineRole>()
                    .Where(s => actionIds.Contains(s.ActionId))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            await DeleteIfAnyAsync(variableScopes, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(variables, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(actionProperties, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(actionEnvironments, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(actionExcludedEnvironments, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(actionChannels, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(actionMachineRoles, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(actions, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(stepProperties, ct).ConfigureAwait(false);
            await DeleteIfAnyAsync(steps, ct).ConfigureAwait(false);

            await repository.DeleteAsync(aggregate.Runbook, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            await repository.DeleteAsync(aggregate.Process, ct).ConfigureAwait(false);
            await repository.DeleteAsync(aggregate.VariableSet, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task LockParentProjectAndSpaceAsync(int projectId, int spaceId, CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsRelational())
            return;

        var spaceRows = await dbContext.Database
            .SqlQuery<int>($"""SELECT id AS "Value" FROM space WHERE id = {spaceId} FOR SHARE""")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        // Default space 1 cannot be deleted via SpaceService.DeleteAsync (DefaultSpaceDeletionException),
        // and IntegrationTestBase truncates the space table before each test class without re-seeding space 1.
        if (spaceRows.Count == 0 && spaceId != 1)
            throw new RunbookEntityNotFoundException("Space", spaceId);

        var projectRows = await dbContext.Database
            .SqlQuery<int>($"""SELECT id AS "Value" FROM project WHERE id = {projectId} AND space_id = {spaceId} FOR SHARE""")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (projectRows.Count == 0)
            throw new RunbookEntityNotFoundException("Project", projectId);
    }

    private async Task<OwnedAggregate> GetOwnedAggregateAsync(
        int runbookId,
        int projectId,
        int spaceId,
        CancellationToken cancellationToken,
        bool asNoTracking = false)
    {
        var runbookQuery = asNoTracking ? repository.QueryNoTracking<Runbook>() : repository.Query<Runbook>();
        var runbook = await runbookQuery
            .FirstOrDefaultAsync(
                r => r.Id == runbookId && r.ProjectId == projectId && r.SpaceId == spaceId,
                cancellationToken)
            .ConfigureAwait(false);

        if (runbook == null)
        {
            throw new RunbookEntityNotFoundException("Runbook", runbookId);
        }

        var processQuery = asNoTracking ? repository.QueryNoTracking<DeploymentProcess>() : repository.Query<DeploymentProcess>();
        var process = await processQuery
            .FirstOrDefaultAsync(
                p => p.Id == runbook.ProcessId
                     && p.ProjectId == projectId
                     && p.SpaceId == spaceId
                     && p.ProcessKind == DeploymentProcessKind.Runbook
                     && p.OwnerId == runbook.Id,
                cancellationToken)
            .ConfigureAwait(false);

        if (process == null)
        {
            throw new RunbookEntityNotFoundException(
                "RunbookProcess",
                runbook.ProcessId,
                "The process does not match the Runbook ownership chain.");
        }

        var variableSetQuery = asNoTracking ? repository.QueryNoTracking<VariableSet>() : repository.Query<VariableSet>();
        var variableSet = await variableSetQuery
            .FirstOrDefaultAsync(
                v => v.Id == runbook.VariableSetId
                     && v.SpaceId == spaceId
                     && v.OwnerType == VariableSetOwnerType.Runbook
                     && v.OwnerId == runbook.Id,
                cancellationToken)
            .ConfigureAwait(false);

        if (variableSet == null)
        {
            throw new RunbookEntityNotFoundException(
                "RunbookVariableSet",
                runbook.VariableSetId,
                "The variable set does not match the Runbook ownership chain.");
        }

        return new OwnedAggregate(runbook, process, variableSet);
    }

    private async Task<(int RunbookId, int ProcessId, int VariableSetId)> ReserveAggregateIdsAsync(
        CancellationToken cancellationToken)
    {
        var runbookIds = await ReserveIdsAsync<Runbook>(1, cancellationToken).ConfigureAwait(false);
        var processIds = await ReserveIdsAsync<DeploymentProcess>(1, cancellationToken).ConfigureAwait(false);
        var variableSetIds = await ReserveIdsAsync<VariableSet>(1, cancellationToken).ConfigureAwait(false);

        return (runbookIds.Single(), processIds.Single(), variableSetIds.Single());
    }

    private async Task<Dictionary<int, int>> ReserveIdMapAsync<TEntity>(
        List<int> sourceIds,
        CancellationToken cancellationToken)
    {
        if (sourceIds.Count == 0) return new Dictionary<int, int>();

        var reserved = await ReserveIdsAsync<TEntity>(sourceIds.Count, cancellationToken).ConfigureAwait(false);
        return sourceIds.Zip(reserved).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    private Task<List<int>> ReserveIdsAsync<TEntity>(int count, CancellationToken cancellationToken)
    {
        var entity = dbContext.Model.FindEntityType(typeof(TEntity));
        var table = StoreObjectIdentifier.Create(entity, StoreObjectType.Table).Value;
        var column = entity.FindPrimaryKey().Properties.Single().GetColumnName(table);
        var tableName = table.Schema == null ? QuoteIdentifier(table.Name) : $"{QuoteIdentifier(table.Schema)}.{QuoteIdentifier(table.Name)}";

        return dbContext.Database.SqlQuery<int>(
            $"""SELECT nextval(pg_get_serial_sequence({tableName}, {column}))::integer AS "Value" FROM generate_series(1, {count})""")
            .ToListAsync(cancellationToken);
    }

    private static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    private async Task InsertIfAnyAsync<TEntity>(List<TEntity> entities, CancellationToken cancellationToken)
        where TEntity : class, IEntity
    {
        if (entities.Count == 0) return;
        await repository.InsertAllAsync(entities, cancellationToken).ConfigureAwait(false);
    }

    private Task NotifyCopyAsync(
        RunbookAggregateCopyStage stage,
        int runbookId,
        int processId,
        int variableSetId,
        CancellationToken cancellationToken)
    {
        return writeObserver?.AfterCopyStageAsync(
            stage,
            runbookId,
            processId,
            variableSetId,
            cancellationToken) ?? Task.CompletedTask;
    }

    private async Task DeleteIfAnyAsync<TEntity>(List<TEntity> entities, CancellationToken cancellationToken)
        where TEntity : class, IEntity
    {
        if (entities.Count == 0) return;
        await repository.DeleteAllAsync(entities, cancellationToken).ConfigureAwait(false);
    }

    private sealed record OwnedAggregate(
        Runbook Runbook,
        DeploymentProcess Process,
        VariableSet VariableSet);
}
