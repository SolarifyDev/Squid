using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Constants;
using Squid.Message.Events.Deployments.Step;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Process.Step;

public interface IDeploymentStepService : IScopedDependency
{
    Task<DeploymentStepCreatedEvent> CreateDeploymentStepAsync(CreateDeploymentStepCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the step at <paramref name="stepOrder"/> of its process: only the step order of the steps at or after it moves up by one,
    /// no other column of any existing step is written and their relative order is kept.
    /// </summary>
    Task<DeploymentStepCreatedEvent> InsertDeploymentStepAsync(CreateDeploymentStepCommand command, int stepOrder, CancellationToken cancellationToken);

    /// <summary>Adds one action to an existing step at <paramref name="actionOrder"/>, the same way; the step and its other actions are never rewritten. Returns the action id.</summary>
    Task<int> InsertActionAsync(int stepId, CreateOrUpdateDeploymentActionModel action, int actionOrder, CancellationToken cancellationToken);

    Task<DeploymentStepUpdatedEvent> UpdateDeploymentStepAsync(UpdateDeploymentStepCommand command, CancellationToken cancellationToken);

    Task<DeploymentStepDeletedEvent> DeleteDeploymentStepsAsync(DeleteDeploymentStepCommand command, CancellationToken cancellationToken);

    Task<DeploymentStepsReorderedEvent> ReorderDeploymentStepsAsync(ReorderDeploymentStepsCommand command, CancellationToken cancellationToken);

    /// <summary>The same reorder as <see cref="ReorderDeploymentStepsAsync"/>, for the canonical step order of a process.</summary>
    Task<DeploymentStepsReorderedEvent> UpdateDeploymentStepOrderAsync(UpdateDeploymentStepOrderCommand command, CancellationToken cancellationToken);

    Task<GetDeploymentStepResponse> GetDeploymentStepByIdAsync(int id, CancellationToken cancellationToken);

    /// <summary>The step, when it belongs to <paramref name="processId"/> (any project deployment process when null).</summary>
    Task<GetDeploymentStepResponse> GetDeploymentStepAsync(int id, int? processId, CancellationToken cancellationToken);

    Task<GetDeploymentStepResponse> GetDeploymentStepAsync(GetDeploymentStepRequest request, CancellationToken cancellationToken);

    Task<GetDeploymentStepsResponse> GetDeploymentStepsAsync(GetDeploymentStepsRequest request, CancellationToken cancellationToken);

    Task<ListDeploymentStepsResponse> ListDeploymentStepsAsync(ListDeploymentStepsRequest request, CancellationToken cancellationToken);
}

public class DeploymentStepService : IDeploymentStepService
{
    // The field the warnings and refusals of a step's actions are named under: the same path the step commands' validation failures use.
    internal const string ActionsField = "Step.Actions";

    private readonly IMapper _mapper;
    private readonly IDeploymentStepDataProvider _stepDataProvider;
    private readonly IDeploymentStepPropertyDataProvider _stepPropertyDataProvider;
    private readonly IDeploymentActionDataProvider _actionDataProvider;
    private readonly IDeploymentActionPropertyDataProvider _actionPropertyDataProvider;
    private readonly IActionEnvironmentDataProvider _actionEnvironmentDataProvider;
    private readonly IActionExcludedEnvironmentDataProvider _actionExcludedEnvironmentDataProvider;
    private readonly IActionChannelDataProvider _actionChannelDataProvider;
    private readonly IActionMachineRoleDataProvider _actionMachineRoleDataProvider;
    private readonly IDeploymentStepSpaceReferences _spaceReferences;
    private readonly IDeploymentActionSpecCheck _actionSpecCheck;
    private readonly Lazy<IAtRestSecretProtector> _protector;
    private readonly IProcessContextGuard _processContextGuard;
    private readonly IGenericDataProvider _transactions;

    public DeploymentStepService(
        IMapper mapper,
        IDeploymentStepDataProvider stepDataProvider,
        IDeploymentStepPropertyDataProvider stepPropertyDataProvider,
        IDeploymentActionDataProvider actionDataProvider,
        IDeploymentActionPropertyDataProvider actionPropertyDataProvider,
        IActionEnvironmentDataProvider actionEnvironmentDataProvider,
        IActionExcludedEnvironmentDataProvider actionExcludedEnvironmentDataProvider,
        IActionChannelDataProvider actionChannelDataProvider,
        IActionMachineRoleDataProvider actionMachineRoleDataProvider,
        IDeploymentStepSpaceReferences spaceReferences,
        IDeploymentActionSpecCheck actionSpecCheck,
        Lazy<IAtRestSecretProtector> protector,
        IProcessContextGuard processContextGuard,
        IGenericDataProvider transactions)
    {
        _mapper = mapper;
        _stepDataProvider = stepDataProvider;
        _stepPropertyDataProvider = stepPropertyDataProvider;
        _actionDataProvider = actionDataProvider;
        _actionPropertyDataProvider = actionPropertyDataProvider;
        _actionEnvironmentDataProvider = actionEnvironmentDataProvider;
        _actionExcludedEnvironmentDataProvider = actionExcludedEnvironmentDataProvider;
        _actionChannelDataProvider = actionChannelDataProvider;
        _actionMachineRoleDataProvider = actionMachineRoleDataProvider;
        _spaceReferences = spaceReferences;
        _actionSpecCheck = actionSpecCheck;
        _protector = protector;
        _processContextGuard = processContextGuard;
        _transactions = transactions;
    }

    public Task<DeploymentStepCreatedEvent> CreateDeploymentStepAsync(CreateDeploymentStepCommand command, CancellationToken cancellationToken) =>
        SaveDraftEditAsync(command.RunbookId, ct => CreateStepCoreAsync(command, ct), cancellationToken);

    private async Task<DeploymentStepCreatedEvent> CreateStepCoreAsync(CreateDeploymentStepCommand command, CancellationToken cancellationToken)
    {
        await ResolveWriteContextAsync(
            command.ProcessId,
            command.ProjectId,
            command.RunbookId,
            command.SpaceId,
            cancellationToken).ConfigureAwait(false);

        await _spaceReferences.EnsureInProcessSpaceAsync(command.ProcessId, command.Step?.Actions, cancellationToken).ConfigureAwait(false);

        ValidateRunScriptPackageOrder(command.Step);

        var stepOrder = await ResolveNextStepOrderAsync(command.ProcessId, cancellationToken).ConfigureAwait(false);

        return await AddDeploymentStepAsync(command, stepOrder, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeploymentStepCreatedEvent> InsertDeploymentStepAsync(CreateDeploymentStepCommand command, int stepOrder, CancellationToken cancellationToken)
    {
        // The importer and deployment-plan applier have already authorized the parent operation.
        await _processContextGuard.ResolveProjectDeploymentAsync(command.ProcessId, command.ProjectId, NormalizeSpaceId(command.SpaceId), command.RunbookId,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await _spaceReferences.EnsureInProcessSpaceAsync(command.ProcessId, command.Step?.Actions, cancellationToken).ConfigureAwait(false);

        ValidateRunScriptPackageOrder(command.Step);

        await _stepDataProvider.OpenStepOrderGapAsync(command.ProcessId, stepOrder, cancellationToken).ConfigureAwait(false);

        return await AddDeploymentStepAsync(command, stepOrder, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> InsertActionAsync(int stepId, CreateOrUpdateDeploymentActionModel action, int actionOrder, CancellationToken cancellationToken)
    {
        var step = await _stepDataProvider.GetDeploymentStepByIdAsync(stepId, cancellationToken).ConfigureAwait(false);
        if (step == null)
        {
            throw new DeploymentEntityNotFoundException("DeploymentStep", stepId);
        }

        await _processContextGuard.ResolveProjectDeploymentAsync(step.ProcessId, cancellationToken: cancellationToken).ConfigureAwait(false);

        await _spaceReferences.EnsureInProcessSpaceAsync(step.ProcessId, [action], cancellationToken).ConfigureAwait(false);

        ValidateRunScriptPackageOrder(step.PackageRequirement, [action]);

        _actionSpecCheck.PrepareForSave([action], "Actions", agentCall: false);

        await _actionDataProvider.OpenActionOrderGapAsync(stepId, actionOrder, cancellationToken).ConfigureAwait(false);

        return await CreateActionAsync(stepId, action, actionOrder, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DeploymentStepCreatedEvent> AddDeploymentStepAsync(CreateDeploymentStepCommand command, int stepOrder, CancellationToken cancellationToken)
    {
        var warnings = _actionSpecCheck.PrepareForSave(command.Step.Actions, ActionsField, _actionSpecCheck.IsAgentCall(command));

        var step = _mapper.Map<DeploymentStep>(command.Step);
        
        step.ProcessId = command.ProcessId;
        step.StepOrder = stepOrder;

        await _stepDataProvider.AddDeploymentStepAsync(step, true, cancellationToken).ConfigureAwait(false);

        if (command.Step.Properties?.Any() == true)
        {
            var properties = _mapper.Map<List<DeploymentStepProperty>>(command.Step.Properties);
            
            properties.ForEach(p => p.StepId = step.Id);

            await _stepPropertyDataProvider.AddDeploymentStepPropertiesAsync(properties, cancellationToken).ConfigureAwait(false);
        }

        if (command.Step.Actions?.Any() == true)
        {
            await CreateActionsAsync(step.Id, command.Step.Actions, cancellationToken).ConfigureAwait(false);
        }

        var stepWithRelatedData = await GetStepWithRelatedDataAsync(step.Id, cancellationToken).ConfigureAwait(false);

        return new DeploymentStepCreatedEvent { Data = stepWithRelatedData, Warnings = warnings };
    }

    public Task<DeploymentStepUpdatedEvent> UpdateDeploymentStepAsync(UpdateDeploymentStepCommand command, CancellationToken cancellationToken) =>
        SaveDraftEditAsync(command.RunbookId, ct => UpdateStepCoreAsync(command, ct), cancellationToken);

    private async Task<DeploymentStepUpdatedEvent> UpdateStepCoreAsync(UpdateDeploymentStepCommand command, CancellationToken cancellationToken)
    {
        var step = await _stepDataProvider.GetDeploymentStepByIdAsync(command.Id, cancellationToken).ConfigureAwait(false);
        
        if (step == null || !BelongsToProcess(step.ProcessId, command.ProcessId)) throw new DeploymentEntityNotFoundException("DeploymentStep", command.Id);

        await ResolveWriteContextAsync(
            step.ProcessId,
            command.ProjectId,
            command.RunbookId,
            command.SpaceId,
            cancellationToken).ConfigureAwait(false);

        await ValidateSubmittedActionIdsAsync(
            step.Id,
            command.Step?.Actions,
            cancellationToken).ConfigureAwait(false);

        await _spaceReferences.EnsureInStepSpaceAsync(step.Id, command.Step?.Actions, cancellationToken).ConfigureAwait(false);

        ValidateRunScriptPackageOrder(command.Step);

        var agentCall = _actionSpecCheck.IsAgentCall(command);

        await EnsureAgentUpdateAcceptedAsync(agentCall, step.Id, command.Step.Actions, cancellationToken).ConfigureAwait(false);

        var warnings = _actionSpecCheck.PrepareForSave(command.Step.Actions, ActionsField, agentCall);

        _mapper.Map(command.Step, step);

        await _stepDataProvider.UpdateDeploymentStepAsync(step, true, cancellationToken).ConfigureAwait(false);

        await _stepPropertyDataProvider.DeleteDeploymentStepPropertiesByStepIdAsync(step.Id, cancellationToken).ConfigureAwait(false);

        if (command.Step.Properties?.Any() == true)
        {
            var properties = _mapper.Map<List<DeploymentStepProperty>>(command.Step.Properties);
            
            properties.ForEach(p => p.StepId = step.Id);

            await _stepPropertyDataProvider.AddDeploymentStepPropertiesAsync(properties, cancellationToken).ConfigureAwait(false);
        }

        await UpsertActionsAsync(step.Id, command.Step.Actions, cancellationToken).ConfigureAwait(false);

        var stepWithRelatedData = await GetStepWithRelatedDataAsync(step.Id, cancellationToken).ConfigureAwait(false);

        return new DeploymentStepUpdatedEvent { Data = stepWithRelatedData, Warnings = warnings };
    }

    private static void ValidateRunScriptPackageOrder(CreateOrUpdateDeploymentStepModel step) =>
        ValidateRunScriptPackageOrder(step?.PackageRequirement, step?.Actions);

    private static void ValidateRunScriptPackageOrder(string packageRequirement, List<CreateOrUpdateDeploymentActionModel> actions)
    {
        if (!string.Equals(packageRequirement, SpecialVariables.PackageRequirements.BeforePackageAcquisition, StringComparison.OrdinalIgnoreCase))
            return;

        var usesPackageScript = actions?.Any(action => string.Equals(action?.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase)
            && RunScriptSourceConfiguration.MayReadPackage(action));

        if (usesPackageScript == true)
            throw new DeploymentValidationException("A Run Script step that uses a package must run after package acquisition.");
    }

    // An AI agent's replacement must match the specs except where the stored step already did not (UpdateDeploymentStepPreviewer runs the same check).
    private async Task EnsureAgentUpdateAcceptedAsync(bool agentCall, int stepId, List<CreateOrUpdateDeploymentActionModel> actions, CancellationToken cancellationToken)
    {
        if (!agentCall) return;

        var errors = await _actionSpecCheck.AgentErrorsAsync(stepId, actions, ActionsField, cancellationToken).ConfigureAwait(false);

        if (errors.Count > 0)
            throw new FluentValidation.ValidationException(errors.Select(e => new FluentValidation.Results.ValidationFailure(e.Field, e.Message)));
    }

    public Task<DeploymentStepDeletedEvent> DeleteDeploymentStepsAsync(DeleteDeploymentStepCommand command, CancellationToken cancellationToken) =>
        SaveDraftEditAsync(command.RunbookId, ct => DeleteStepsCoreAsync(command, ct), cancellationToken);

    private async Task<DeploymentStepDeletedEvent> DeleteStepsCoreAsync(DeleteDeploymentStepCommand command, CancellationToken cancellationToken)
    {
        if (command.RunbookId.HasValue && (command.Ids == null
            || command.Ids.Count == 0
            || command.Ids.Any(id => id <= 0)
            || command.Ids.Distinct().Count() != command.Ids.Count))
        {
            throw new ProcessContextMismatchException(
                "Every submitted deployment step ID must be positive and unique.");
        }

        var steps = (await _stepDataProvider.GetDeploymentStepsByIdsAsync(command.Ids, cancellationToken).ConfigureAwait(false))
            .Where(s => BelongsToProcess(s.ProcessId, command.ProcessId)).ToList();
        var processIds = steps.Select(s => s.ProcessId).Distinct().ToList();

        if (command.RunbookId.HasValue)
        {
            await ResolveSubmittedStepsAsync(
                command.Ids, steps, command.ProcessId, command.ProjectId, command.RunbookId, command.SpaceId,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Preserve the deployment API's batch delete and FailIds response, but do
            // not let any part of a mixed batch target a Runbook without its context.
            var normalizedSpaceId = NormalizeSpaceId(command.SpaceId);
            foreach (var processId in processIds)
                await ResolveWriteContextAsync(processId, command.ProjectId, null, normalizedSpaceId, cancellationToken).ConfigureAwait(false);
        }

        await _stepDataProvider.DeleteDeploymentStepsAsync(steps, cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var processId in processIds)
            await ReindexStepOrdersAsync(processId, cancellationToken).ConfigureAwait(false);

        return new DeploymentStepDeletedEvent
        {
            Data = new DeleteDeploymentStepResponseData
            {
                FailIds = command.Ids.Except(steps.Select(s => s.Id)).ToList()
            }
        };
    }

    public Task<DeploymentStepsReorderedEvent> ReorderDeploymentStepsAsync(ReorderDeploymentStepsCommand command, CancellationToken cancellationToken) =>
        SaveDraftEditAsync(command.RunbookId, ct => ReorderAsync(
            command.ProcessId, command.StepOrders, command.SpaceId, command.ProjectId, command.RunbookId, ct), cancellationToken);

    public Task<DeploymentStepsReorderedEvent> UpdateDeploymentStepOrderAsync(UpdateDeploymentStepOrderCommand command, CancellationToken cancellationToken) =>
        SaveDraftEditAsync(command.RunbookId, ct => ReorderAsync(
            command.ProcessId, command.StepOrders, command.SpaceId, null, command.RunbookId, ct), cancellationToken);

    // Publishing may read the draft at any time. All writes for one edit must become visible together.
    private Task<T> SaveDraftEditAsync<T>(int? runbookId, Func<CancellationToken, Task<T>> edit, CancellationToken ct) =>
        runbookId.HasValue ? _transactions.ExecuteInTransactionAsync(edit, ct) : edit(ct);

    private async Task<DeploymentStepsReorderedEvent> ReorderAsync(
        int processId, List<StepOrderItem> stepOrders, int? spaceId, int? projectId, int? runbookId,
        CancellationToken cancellationToken)
    {
        await ResolveWriteContextAsync(processId, projectId, runbookId, spaceId, cancellationToken).ConfigureAwait(false);

        var existingSteps = await _stepDataProvider.GetDeploymentStepsByProcessIdAsync(processId, cancellationToken).ConfigureAwait(false);
        if (runbookId.HasValue)
        {
            if (stepOrders.Select(o => o.StepId).Distinct().Count() != stepOrders.Count)
                throw new ProcessContextMismatchException("Every submitted deployment step must be unique.");

            await ResolveSubmittedStepsAsync(
                stepOrders.Select(o => o.StepId).ToList(),
                existingSteps, processId, projectId, runbookId, spaceId, cancellationToken).ConfigureAwait(false);
        }

        var existingStepIds = existingSteps.Select(s => s.Id).ToHashSet();
        var submittedStepIds = stepOrders.Select(o => o.StepId).ToHashSet();

        if (!submittedStepIds.SetEquals(existingStepIds))
            throw new InvalidOperationException($"StepOrders must include all steps for process {processId}. Expected: [{string.Join(", ", existingStepIds)}], Got: [{string.Join(", ", submittedStepIds)}]");

        // Normalize client-provided ordering to contiguous 1-based values
        var sortedOrders = stepOrders.OrderBy(o => o.StepOrder).ToList();
        var orderLookup = new Dictionary<int, int>();

        for (var i = 0; i < sortedOrders.Count; i++)
            orderLookup[sortedOrders[i].StepId] = i + 1;

        // Phase 1: Set temporary negative orders to avoid unique constraint violations on (process_id, step_order)
        for (var i = 0; i < existingSteps.Count; i++)
        {
            existingSteps[i].StepOrder = -(i + 1);
            var isLast = i == existingSteps.Count - 1;
            await _stepDataProvider.UpdateDeploymentStepAsync(existingSteps[i], isLast, cancellationToken).ConfigureAwait(false);
        }

        // Phase 2: Set real orders — all steps now have negative values, so no conflicts
        for (var i = 0; i < existingSteps.Count; i++)
        {
            existingSteps[i].StepOrder = orderLookup[existingSteps[i].Id];
            var isLast = i == existingSteps.Count - 1;
            await _stepDataProvider.UpdateDeploymentStepAsync(existingSteps[i], isLast, cancellationToken).ConfigureAwait(false);
        }

        var reorderedSteps = new List<DeploymentStepDto>();

        foreach (var step in existingSteps.OrderBy(s => s.StepOrder))
        {
            var stepDto = await GetStepWithRelatedDataAsync(step.Id, cancellationToken).ConfigureAwait(false);
            reorderedSteps.Add(stepDto);
        }

        return new DeploymentStepsReorderedEvent { Data = reorderedSteps };
    }

    public async Task<ListDeploymentStepsResponse> ListDeploymentStepsAsync(ListDeploymentStepsRequest request, CancellationToken cancellationToken)
    {
        PagedResult<DeploymentStep> page;
        if (request.RunbookId is int runbookId)
        {
            await ResolveReadContextAsync(request.ProcessId, null, runbookId, request.SpaceId, cancellationToken).ConfigureAwait(false);
            page = await _stepDataProvider.GetRunbookStepPageAsync(request.ProcessId, runbookId, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (!await CanListOrdinaryStepsAsync(request.ProcessId, request.SpaceId, cancellationToken).ConfigureAwait(false))
                return new ListDeploymentStepsResponse { Data = new PagedResult<DeploymentStepDto>() };
            page = await _stepDataProvider.GetDeploymentStepPageAsync(request.ProcessId, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);
        }

        var items = await MapStepsWithRelatedDataAsync(page.Items, cancellationToken).ConfigureAwait(false);

        return new ListDeploymentStepsResponse { Data = new PagedResult<DeploymentStepDto> { Items = items, TotalCount = page.TotalCount } };
    }

    // A step addressed under a process (canonical routes) must belong to it; a legacy route names no process.
    private static bool BelongsToProcess(int stepProcessId, int? processId) => processId == null || stepProcessId == processId;

    public async Task<GetDeploymentStepsResponse> GetDeploymentStepsAsync(GetDeploymentStepsRequest request, CancellationToken cancellationToken)
    {
        if (request.RunbookId.HasValue || request.ProjectId.HasValue)
            await ResolveReadContextAsync(request.ProcessId, request.ProjectId, request.RunbookId, request.SpaceId, cancellationToken).ConfigureAwait(false);
        else if (!await CanListOrdinaryStepsAsync(request.ProcessId, request.SpaceId, cancellationToken).ConfigureAwait(false))
            return new GetDeploymentStepsResponse { Data = new GetDeploymentStepsResponseData { Steps = [] } };

        var (count, data) = await _stepDataProvider.GetDeploymentStepPagingAsync(
            request.ProcessId, request.PageIndex, request.PageSize, cancellationToken).ConfigureAwait(false);

        var steps = await MapStepsWithRelatedDataAsync(data, cancellationToken).ConfigureAwait(false);

        return new GetDeploymentStepsResponse
        {
            Data = new GetDeploymentStepsResponseData { Count = count, Steps = steps }
        };
    }

    public Task<GetDeploymentStepResponse> GetDeploymentStepByIdAsync(int id, CancellationToken cancellationToken) =>
        GetDeploymentStepAsync(id, null, cancellationToken);

    public Task<GetDeploymentStepResponse> GetDeploymentStepAsync(int id, int? processId, CancellationToken cancellationToken) =>
        GetDeploymentStepAsync(new GetDeploymentStepRequest { Id = id, ProcessId = processId }, cancellationToken);

    public async Task<GetDeploymentStepResponse> GetDeploymentStepAsync(
        GetDeploymentStepRequest request,
        CancellationToken cancellationToken)
    {
        var step = await _stepDataProvider.GetDeploymentStepByIdAsync(request.Id, cancellationToken).ConfigureAwait(false);
        if (step == null || !BelongsToProcess(step.ProcessId, request.ProcessId))
        {
            throw new DeploymentEntityNotFoundException("DeploymentStep", request.Id);
        }

        await ResolveReadContextAsync(
            step.ProcessId,
            request.ProjectId,
            request.RunbookId,
            request.SpaceId,
            cancellationToken,
            explicitProcessId: request.ProcessId.HasValue).ConfigureAwait(false);

        var stepWithRelatedData = (await MapStepsWithRelatedDataAsync([step], cancellationToken).ConfigureAwait(false))[0];
        return new GetDeploymentStepResponse { Data = stepWithRelatedData };
    }

    // Legacy lists are empty for an absent process. Existing processes still require the full context and permission checks.
    private async Task<bool> CanListOrdinaryStepsAsync(int processId, int? spaceId, CancellationToken ct)
    {
        if (processId <= 0) return false;

        try
        {
            await ResolveReadContextAsync(processId, null, null, spaceId, ct).ConfigureAwait(false);
            return true;
        }
        catch (DeploymentEntityNotFoundException ex) when (ex.EntityType == nameof(DeploymentProcess) && Equals(ex.EntityId, processId))
        {
            return false;
        }
    }

    private async Task<ProcessContext> ResolveReadContextAsync(
        int processId,
        int? projectId,
        int? runbookId,
        int? spaceId,
        CancellationToken cancellationToken,
        bool explicitProcessId = true)
    {
        if (!explicitProcessId && processId <= 0)
        {
            throw new ProcessContextMismatchException(
                "ProcessId context is required when a step has no persisted process.");
        }

        return await _processContextGuard.ResolveForReadAsync(
            new ProcessContextRequest(processId, NormalizeSpaceId(spaceId), projectId, runbookId),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProcessContext> ResolveWriteContextAsync(
        int processId,
        int? projectId,
        int? runbookId,
        int? spaceId,
        CancellationToken cancellationToken)
    {
        return await _processContextGuard.ResolveForWriteAsync(
            new ProcessContextRequest(processId, NormalizeSpaceId(spaceId), projectId, runbookId),
            cancellationToken).ConfigureAwait(false);
    }

    private static int? NormalizeSpaceId(int? spaceId) => spaceId is > 0 ? spaceId : null;

    private async Task ResolveSubmittedStepsAsync(
        IReadOnlyCollection<int> submittedStepIds,
        List<DeploymentStep> persistedSteps,
        int? expectedProcessId,
        int? projectId,
        int? runbookId,
        int? spaceId,
        CancellationToken cancellationToken)
    {
        var distinctStepIds = submittedStepIds?.Where(id => id > 0).Distinct().ToList()
            ?? new List<int>();
        var distinctPersistedSteps = persistedSteps
            .Where(step => distinctStepIds.Contains(step.Id))
            .ToList();

        if (distinctStepIds.Count == 0 || distinctPersistedSteps.Count != distinctStepIds.Count)
        {
            throw new ProcessContextMismatchException(
                "Every submitted deployment step must exist in the resolved process.");
        }

        var processIds = distinctPersistedSteps.Select(step => step.ProcessId).Distinct().ToList();
        if (processIds.Count != 1)
        {
            throw new ProcessContextMismatchException(
                "Every submitted deployment step must belong to the same process.");
        }

        var resolvedProcessId = processIds[0];
        if (expectedProcessId.HasValue && resolvedProcessId != expectedProcessId.Value)
        {
            throw new ProcessContextMismatchException(
                $"Submitted deployment steps do not belong to process {expectedProcessId.Value}.");
        }

        await ResolveWriteContextAsync(resolvedProcessId, projectId, runbookId, spaceId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidateSubmittedActionIdsAsync(
        int stepId,
        List<CreateOrUpdateDeploymentActionModel> actions,
        CancellationToken cancellationToken)
    {
        if (actions == null || actions.Count == 0)
        {
            return;
        }

        var submittedActionIds = actions
            .Where(action => action.Id is > 0)
            .Select(action => action.Id.Value)
            .ToList();

        if (submittedActionIds.Count != submittedActionIds.Distinct().Count())
        {
            throw new ProcessContextMismatchException("A deployment action cannot be submitted more than once.");
        }

        if (submittedActionIds.Count == 0)
        {
            return;
        }

        var allBelongToStep = await _actionDataProvider
            .AllBelongToStepAsync(submittedActionIds, stepId, cancellationToken)
            .ConfigureAwait(false);

        if (!allBelongToStep)
        {
            throw new ProcessContextMismatchException(
                "Every submitted deployment action must belong to the resolved deployment step.");
        }
    }

    private async Task<DeploymentStepDto> GetStepWithRelatedDataAsync(int stepId, CancellationToken cancellationToken)
    {
        var step = await _stepDataProvider.GetDeploymentStepByIdAsync(stepId, cancellationToken).ConfigureAwait(false);
        if (step == null) return null;

        return (await MapStepsWithRelatedDataAsync([step], cancellationToken).ConfigureAwait(false))[0];
    }

    // One query per table for all the steps together, however many there are: asked step by step and action by action, 14 steps took a hundred queries.
    private async Task<List<DeploymentStepDto>> MapStepsWithRelatedDataAsync(List<DeploymentStep> steps, CancellationToken cancellationToken)
    {
        if (steps.Count == 0) return new List<DeploymentStepDto>();

        var stepIds = steps.Select(s => s.Id).ToList();
        var stepProperties = await _stepPropertyDataProvider.GetDeploymentStepPropertiesByStepIdsAsync(stepIds, cancellationToken).ConfigureAwait(false);
        var actions = await _actionDataProvider.GetDeploymentActionsByStepIdsAsync(stepIds, cancellationToken).ConfigureAwait(false);
        var actionDtos = await MapActionsWithRelatedDataAsync(actions, cancellationToken).ConfigureAwait(false);

        var propertiesByStep = stepProperties.ToLookup(p => p.StepId);
        var actionsByStep = actionDtos.ToLookup(a => a.StepId);
        var stepDtos = _mapper.Map<List<DeploymentStepDto>>(steps);

        foreach (var step in stepDtos)
        {
            step.Properties = _mapper.Map<List<DeploymentStepPropertyDto>>(propertiesByStep[step.Id]);
            step.Actions = actionsByStep[step.Id].ToList();
        }

        return stepDtos;
    }

    private async Task<List<DeploymentActionDto>> MapActionsWithRelatedDataAsync(List<DeploymentAction> actions, CancellationToken cancellationToken)
    {
        var actionIds = actions.Select(a => a.Id).ToList();
        var properties = await _actionPropertyDataProvider.GetDeploymentActionPropertiesByActionIdsAsync(actionIds, cancellationToken).ConfigureAwait(false);
        var environments = await _actionEnvironmentDataProvider.GetActionEnvironmentsByActionIdsAsync(actionIds, cancellationToken).ConfigureAwait(false);
        var excludedEnvironments = await _actionExcludedEnvironmentDataProvider.GetActionExcludedEnvironmentsByActionIdsAsync(actionIds, cancellationToken).ConfigureAwait(false);
        var channels = await _actionChannelDataProvider.GetActionChannelsByActionIdsAsync(actionIds, cancellationToken).ConfigureAwait(false);

        var propertiesByAction = properties.ToLookup(p => p.ActionId);
        var environmentsByAction = environments.ToLookup(e => e.ActionId, e => e.EnvironmentId);
        var excludedEnvironmentsByAction = excludedEnvironments.ToLookup(e => e.ActionId, e => e.EnvironmentId);
        var channelsByAction = channels.ToLookup(c => c.ActionId, c => c.ChannelId);
        var actionDtos = _mapper.Map<List<DeploymentActionDto>>(actions);

        foreach (var action in actionDtos)
        {
            action.Properties = _mapper.Map<List<DeploymentActionPropertyDto>>(propertiesByAction[action.Id]);
            SecretActionProperties.Mask(action.Properties, _protector);
            action.Environments = environmentsByAction[action.Id].ToList();
            action.ExcludedEnvironments = excludedEnvironmentsByAction[action.Id].ToList();
            action.Channels = channelsByAction[action.Id].ToList();
        }

        return actionDtos;
    }

    private async Task ReindexStepOrdersAsync(int processId, CancellationToken cancellationToken)
    {
        var steps = await _stepDataProvider.GetDeploymentStepsByProcessIdAsync(processId, cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < steps.Count; i++)
        {
            var expectedOrder = i + 1;

            if (steps[i].StepOrder == expectedOrder) continue;

            steps[i].StepOrder = -(i + 1);
            await _stepDataProvider.UpdateDeploymentStepAsync(steps[i], false, cancellationToken).ConfigureAwait(false);
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var expectedOrder = i + 1;

            if (steps[i].StepOrder == expectedOrder) continue;

            steps[i].StepOrder = expectedOrder;
            var isLast = i == steps.Count - 1;
            await _stepDataProvider.UpdateDeploymentStepAsync(steps[i], isLast, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> ResolveNextStepOrderAsync(int processId, CancellationToken cancellationToken)
    {
        var existingSteps = await _stepDataProvider.GetDeploymentStepsByProcessIdAsync(processId, cancellationToken).ConfigureAwait(false);

        return existingSteps.Count == 0 ? 1 : existingSteps.Max(s => s.StepOrder) + 1;
    }

    private async Task CreateActionsAsync(int stepId, List<CreateOrUpdateDeploymentActionModel> actions, CancellationToken cancellationToken)
    {
        for (var i = 0; i < actions.Count; i++)
        {
            await CreateActionAsync(stepId, actions[i], i + 1, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UpsertActionsAsync(int stepId, List<CreateOrUpdateDeploymentActionModel> actions, CancellationToken cancellationToken)
    {
        actions ??= new List<CreateOrUpdateDeploymentActionModel>();

        var existingActions = await _actionDataProvider.GetDeploymentActionsByStepIdAsync(stepId, cancellationToken).ConfigureAwait(false);
        var existingActionsById = existingActions.ToDictionary(a => a.Id);
        var hasExplicitActionIds = actions.Any(a => a.Id is > 0);
        var retainedActionIds = new HashSet<int>();

        if (actions.Count > 0)
        {
            await AssignTemporaryActionOrdersAsync(existingActions, cancellationToken).ConfigureAwait(false);
        }

        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var existingAction = ResolveExistingAction(stepId, action, existingActions, existingActionsById, retainedActionIds, i, hasExplicitActionIds);

            if (existingAction == null)
            {
                await CreateActionAsync(stepId, action, i + 1, cancellationToken).ConfigureAwait(false);
                continue;
            }

            _mapper.Map(action, existingAction);
            existingAction.StepId = stepId;
            existingAction.ActionOrder = i + 1;

            await _actionDataProvider.UpdateDeploymentActionAsync(existingAction, true, cancellationToken).ConfigureAwait(false);
            await ReplaceActionRelatedDataAsync(existingAction.Id, action, cancellationToken).ConfigureAwait(false);
        }

        var removedActions = existingActions.Where(a => !retainedActionIds.Contains(a.Id)).ToList();

        foreach (var removedAction in removedActions)
        {
            await _actionDataProvider.DeleteDeploymentActionAsync(removedAction, true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task AssignTemporaryActionOrdersAsync(List<DeploymentAction> existingActions, CancellationToken cancellationToken)
    {
        for (var i = 0; i < existingActions.Count; i++)
        {
            existingActions[i].ActionOrder = -(i + 1);
            var isLast = i == existingActions.Count - 1;
            await _actionDataProvider.UpdateDeploymentActionAsync(existingActions[i], isLast, cancellationToken).ConfigureAwait(false);
        }
    }

    private static DeploymentAction ResolveExistingAction(
        int stepId,
        CreateOrUpdateDeploymentActionModel action,
        List<DeploymentAction> existingActions,
        Dictionary<int, DeploymentAction> existingActionsById,
        HashSet<int> retainedActionIds,
        int actionIndex,
        bool hasExplicitActionIds)
    {
        if (action.Id is > 0)
        {
            if (!existingActionsById.TryGetValue(action.Id.Value, out var existingAction))
                throw new ProcessContextMismatchException($"DeploymentAction {action.Id.Value} does not belong to DeploymentStep {stepId}.");

            if (!retainedActionIds.Add(existingAction.Id))
                throw new ProcessContextMismatchException("A deployment action cannot be submitted more than once.");

            return existingAction;
        }

        if (hasExplicitActionIds || actionIndex >= existingActions.Count) return null;

        var fallbackAction = existingActions[actionIndex];

        if (!retainedActionIds.Add(fallbackAction.Id)) return null;

        return fallbackAction;
    }

    private async Task ReplaceActionRelatedDataAsync(int actionId, CreateOrUpdateDeploymentActionModel action, CancellationToken cancellationToken)
    {
        var properties = _mapper.Map<List<DeploymentActionProperty>>(action.Properties ?? new List<ActionPropertyModel>());
        properties.ForEach(p => p.ActionId = actionId);
        await _actionPropertyDataProvider.UpdateDeploymentActionPropertiesAsync(actionId, properties, cancellationToken).ConfigureAwait(false);

        await _actionEnvironmentDataProvider.DeleteActionEnvironmentsByActionIdAsync(actionId, cancellationToken).ConfigureAwait(false);
        await PersistActionEnvironmentsAsync(actionId, action.Environments, cancellationToken).ConfigureAwait(false);

        await _actionExcludedEnvironmentDataProvider.DeleteActionExcludedEnvironmentsByActionIdAsync(actionId, cancellationToken).ConfigureAwait(false);
        await PersistActionExcludedEnvironmentsAsync(actionId, action.ExcludedEnvironments, cancellationToken).ConfigureAwait(false);

        await _actionChannelDataProvider.DeleteActionChannelsByActionIdAsync(actionId, cancellationToken).ConfigureAwait(false);
        await PersistActionChannelsAsync(actionId, action.Channels, cancellationToken).ConfigureAwait(false);

        await _actionMachineRoleDataProvider.DeleteActionMachineRolesByActionIdAsync(actionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CreateActionAsync(int stepId, CreateOrUpdateDeploymentActionModel action, int actionOrder, CancellationToken cancellationToken)
    {
        var mappedAction = _mapper.Map<DeploymentAction>(action);

        mappedAction.StepId = stepId;
        mappedAction.ActionOrder = actionOrder;

        await _actionDataProvider.AddDeploymentActionAsync(mappedAction, true, cancellationToken).ConfigureAwait(false);

        await PersistActionPropertiesAsync(mappedAction.Id, action.Properties, cancellationToken).ConfigureAwait(false);
        await PersistActionEnvironmentsAsync(mappedAction.Id, action.Environments, cancellationToken).ConfigureAwait(false);
        await PersistActionExcludedEnvironmentsAsync(mappedAction.Id, action.ExcludedEnvironments, cancellationToken).ConfigureAwait(false);
        await PersistActionChannelsAsync(mappedAction.Id, action.Channels, cancellationToken).ConfigureAwait(false);

        return mappedAction.Id;
    }

    private async Task PersistActionPropertiesAsync(int actionId, List<ActionPropertyModel> properties, CancellationToken cancellationToken)
    {
        if (properties?.Any() != true) return;

        var mapped = _mapper.Map<List<DeploymentActionProperty>>(properties);
        mapped.ForEach(p => p.ActionId = actionId);

        await _actionPropertyDataProvider.AddDeploymentActionPropertiesAsync(mapped, cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistActionEnvironmentsAsync(int actionId, List<int> environmentIds, CancellationToken cancellationToken)
    {
        if (environmentIds == null || environmentIds.Count == 0) return;

        var entities = environmentIds.Select(id => new ActionEnvironment { ActionId = actionId, EnvironmentId = id }).ToList();

        await _actionEnvironmentDataProvider.AddActionEnvironmentsAsync(entities, cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistActionExcludedEnvironmentsAsync(int actionId, List<int> environmentIds, CancellationToken cancellationToken)
    {
        if (environmentIds == null || environmentIds.Count == 0) return;

        var entities = environmentIds.Select(id => new ActionExcludedEnvironment { ActionId = actionId, EnvironmentId = id }).ToList();

        await _actionExcludedEnvironmentDataProvider.AddActionExcludedEnvironmentsAsync(entities, cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistActionChannelsAsync(int actionId, List<int> channelIds, CancellationToken cancellationToken)
    {
        if (channelIds == null || channelIds.Count == 0) return;

        var entities = channelIds.Select(id => new ActionChannel { ActionId = actionId, ChannelId = id }).ToList();

        await _actionChannelDataProvider.AddActionChannelsAsync(entities, cancellationToken).ConfigureAwait(false);
    }
}
