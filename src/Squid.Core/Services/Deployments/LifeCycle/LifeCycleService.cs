using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.LifeCycle.Exceptions;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Enums.Deployments;
using Squid.Message.Events.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.LifeCycle;

namespace Squid.Core.Services.Deployments.LifeCycle;

public interface ILifeCycleService : IScopedDependency
{
    Task<LifeCycleCreateEvent> CreateLifeCycleAsync(CreateLifeCycleCommand command, CancellationToken cancellationToken);

    Task<LifeCycleUpdatedEvent> UpdateLifeCycleAsync(UpdateLifeCycleCommand command, CancellationToken cancellationToken);

    Task<LifeCycleDeletedEvent> DeleteLifeCyclesAsync(DeleteLifeCyclesCommand command, CancellationToken cancellationToken);

    Task<GetLifeCycleResponse> GetLifecycleAsync(GetLifecycleRequest request, CancellationToken cancellationToken);

    Task<ListLifecyclesResponse> ListLifecyclesAsync(ListLifecyclesRequest request, CancellationToken cancellationToken);

    Task<GetLifecycleDetailResponse> GetLifecycleDetailAsync(GetLifecycleDetailRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Adds one phase (with its environments) to an existing lifecycle at <paramref name="sortOrder"/>: only the sort order of the phases at
    /// or after it moves up by one; the lifecycle and its other phases are never rewritten. Returns the phase id.
    /// </summary>
    Task<int> InsertPhaseAsync(int lifecycleId, LifecyclePhaseModel phase, int sortOrder, CancellationToken cancellationToken);
}

public class LifeCycleService(IMapper mapper, ILifeCycleDataProvider lifeCycleDataProvider, ISpaceReferenceValidator spaceReferences)
    : ILifeCycleService
{
    public async Task<LifeCycleCreateEvent> CreateLifeCycleAsync(CreateLifeCycleCommand command, CancellationToken cancellationToken)
    {
        var lifecycle = mapper.Map<Lifecycle>(command.LifecyclePhase.Lifecycle);
        var phases = mapper.Map<List<LifecyclePhase>>(command.LifecyclePhase.Phases);

        await EnsureEnvironmentsInSpaceAsync(lifecycle.SpaceId, command.LifecyclePhase.Phases, [], cancellationToken).ConfigureAwait(false);

        await lifeCycleDataProvider.AddLifecycleAsync(lifecycle, cancellationToken: cancellationToken).ConfigureAwait(false);

        phases.ForEach(x => x.LifecycleId = lifecycle.Id);
        await lifeCycleDataProvider.AddPhasesAsync(phases, cancellationToken: cancellationToken).ConfigureAwait(false);

        await InsertLifecyclePhaseEnvironmentsAsync(command.LifecyclePhase.Phases, phases, cancellationToken).ConfigureAwait(false);

        return new LifeCycleCreateEvent
        {
            Data = new CreateLifeCycleResponseData
            {
                LifecyclePhase = BuildLifecycleDetailDto(lifecycle, phases)
            }
        };
    }

    public async Task<LifeCycleUpdatedEvent> UpdateLifeCycleAsync(UpdateLifeCycleCommand command, CancellationToken cancellationToken)
    {
        var lifecycle = await lifeCycleDataProvider.GetLifecycleByIdAsync(command.Id, cancellationToken).ConfigureAwait(false) ?? throw LifecycleNotFoundException.OnUpdate(command.Id);

        var existingPhases = await lifeCycleDataProvider.GetPhasesByLifecycleIdAsync(lifecycle.Id, cancellationToken).ConfigureAwait(false);
        var storedEnvironmentIds = await StoredEnvironmentIdsAsync(existingPhases, cancellationToken).ConfigureAwait(false);

        await EnsureEnvironmentsInSpaceAsync(lifecycle.SpaceId, command.LifecyclePhase.Phases, storedEnvironmentIds, cancellationToken).ConfigureAwait(false);

        mapper.Map(command.LifecyclePhase.Lifecycle, lifecycle);

        await lifeCycleDataProvider.UpdateLifecycleAsync(lifecycle, cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var phase in existingPhases)
        {
            await lifeCycleDataProvider.DeletePhaseEnvironmentsByPhaseIdAsync(phase.Id, cancellationToken).ConfigureAwait(false);
            await lifeCycleDataProvider.DeletePhaseAsync(phase, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var newPhases = mapper.Map<List<LifecyclePhase>>(command.LifecyclePhase.Phases);
        newPhases.ForEach(x => x.LifecycleId = lifecycle.Id);

        await lifeCycleDataProvider.AddPhasesAsync(newPhases, cancellationToken: cancellationToken).ConfigureAwait(false);

        await InsertLifecyclePhaseEnvironmentsAsync(command.LifecyclePhase.Phases, newPhases, cancellationToken).ConfigureAwait(false);

        return new LifeCycleUpdatedEvent
        {
            Data = new UpdateLifeCycleResponseData
            {
                LifecyclePhase = BuildLifecycleDetailDto(lifecycle, newPhases)
            }
        };
    }

    public async Task<int> InsertPhaseAsync(int lifecycleId, LifecyclePhaseModel phase, int sortOrder, CancellationToken cancellationToken)
    {
        await EnsurePhaseEnvironmentsInSpaceAsync(lifecycleId, phase, cancellationToken).ConfigureAwait(false);

        var entity = mapper.Map<LifecyclePhase>(phase);

        entity.LifecycleId = lifecycleId;
        entity.SortOrder = sortOrder;

        await lifeCycleDataProvider.OpenPhaseOrderGapAsync(lifecycleId, sortOrder, cancellationToken).ConfigureAwait(false);
        await lifeCycleDataProvider.AddPhasesAsync([entity], cancellationToken: cancellationToken).ConfigureAwait(false);
        await InsertLifecyclePhaseEnvironmentsAsync([phase], [entity], cancellationToken).ConfigureAwait(false);

        return entity.Id;
    }

    private async Task EnsurePhaseEnvironmentsInSpaceAsync(int lifecycleId, LifecyclePhaseModel phase, CancellationToken cancellationToken)
    {
        var lifecycle = await lifeCycleDataProvider.GetLifecycleByIdAsync(lifecycleId, cancellationToken).ConfigureAwait(false) ?? throw new LifecycleNotFoundException(lifecycleId);
        var existingPhases = await lifeCycleDataProvider.GetPhasesByLifecycleIdAsync(lifecycleId, cancellationToken).ConfigureAwait(false);
        var storedEnvironmentIds = await StoredEnvironmentIdsAsync(existingPhases, cancellationToken).ConfigureAwait(false);

        await EnsureEnvironmentsInSpaceAsync(lifecycle.SpaceId, [phase], storedEnvironmentIds, cancellationToken).ConfigureAwait(false);
    }

    // The environments the lifecycle's phases already target: a write keeps them as they are and is checked only for the ones it adds.
    private async Task<List<int>> StoredEnvironmentIdsAsync(List<LifecyclePhase> phases, CancellationToken cancellationToken)
    {
        if (phases.Count == 0) return [];

        var phaseEnvironments = await lifeCycleDataProvider.GetPhaseEnvironmentsByPhaseIdsAsync(phases.Select(p => p.Id).ToList(), cancellationToken).ConfigureAwait(false);

        return phaseEnvironments.Select(pe => pe.EnvironmentId).ToList();
    }

    private Task EnsureEnvironmentsInSpaceAsync(int spaceId, List<LifecyclePhaseModel> phaseModels, List<int> storedEnvironmentIds, CancellationToken cancellationToken) => spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Environment, TargetEnvironmentIds(phaseModels), storedEnvironmentIds, cancellationToken);

    private static IEnumerable<int> TargetEnvironmentIds(List<LifecyclePhaseModel> phaseModels) => (phaseModels ?? []).SelectMany(p => (p.AutomaticDeploymentTargetIds ?? []).Concat(p.OptionalDeploymentTargetIds ?? []));

    public async Task<LifeCycleDeletedEvent> DeleteLifeCyclesAsync(DeleteLifeCyclesCommand command, CancellationToken cancellationToken)
    {
        var lifecycles = await lifeCycleDataProvider.GetLifecyclesByIdAsync(command.Ids, cancellationToken).ConfigureAwait(false);

        await lifeCycleDataProvider.DeleteLifecyclesAsync(lifecycles, cancellationToken: cancellationToken).ConfigureAwait(false);

        var lifecycleIds = lifecycles.Select(x => x.Id).ToList();
        var failIds = command.Ids.Except(lifecycleIds).ToList();

        return new LifeCycleDeletedEvent
        {
            Data = new DeleteLifeCyclesResponseData
            {
                FailIds = failIds
            }
        };
    }

    public async Task<GetLifeCycleResponse> GetLifecycleAsync(GetLifecycleRequest request, CancellationToken cancellationToken)
    {
        var (count, lifecyclePhases) = await lifeCycleDataProvider.GetLifecyclePhasePagingAsync(request.SpaceId, request.PageIndex, request.PageSize, cancellationToken).ConfigureAwait(false);

        await PopulateLifecyclePhaseEnvironmentTargetIdsAsync(lifecyclePhases, cancellationToken).ConfigureAwait(false);

        return new GetLifeCycleResponse
        {
            Data = new GetLifeCycleResponseData
            {
                Count = count, LifeCycles = lifecyclePhases
            }
        };
    }

    public async Task<ListLifecyclesResponse> ListLifecyclesAsync(ListLifecyclesRequest request, CancellationToken cancellationToken)
    {
        var page = await lifeCycleDataProvider.GetLifecyclePageAsync(request.SpaceId!.Value, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);

        await PopulateLifecyclePhaseEnvironmentTargetIdsAsync(page.Items, cancellationToken).ConfigureAwait(false);

        return new ListLifecyclesResponse { Data = page };
    }

    public async Task<GetLifecycleDetailResponse> GetLifecycleDetailAsync(GetLifecycleDetailRequest request, CancellationToken cancellationToken)
    {
        var lifecycle = await lifeCycleDataProvider.GetLifecycleByIdInSpaceAsync(request.Id, request.SpaceId!.Value, cancellationToken).ConfigureAwait(false) ?? throw new LifecycleNotFoundException(request.Id);
        var phases = await lifeCycleDataProvider.GetPhasesByLifecycleIdAsync(lifecycle.Id, cancellationToken).ConfigureAwait(false);
        var detail = BuildLifecycleDetailDto(lifecycle, phases);

        await PopulateLifecyclePhaseEnvironmentTargetIdsAsync([detail], cancellationToken).ConfigureAwait(false);

        return new GetLifecycleDetailResponse { Data = detail };
    }

    private async Task PopulateLifecyclePhaseEnvironmentTargetIdsAsync(List<LifecycleDetailDto> lifecycleDetails, CancellationToken cancellationToken)
    {
        var allPhaseIds = lifecycleDetails.SelectMany(lp => lp.Phases.Select(p => p.Id)).ToList();
        if (allPhaseIds.Count == 0) return;

        var phaseEnvironments = await lifeCycleDataProvider.GetPhaseEnvironmentsByPhaseIdsAsync(allPhaseIds, cancellationToken).ConfigureAwait(false);

        var grouped = phaseEnvironments.GroupBy(pe => pe.PhaseId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var lp in lifecycleDetails)
        {
            foreach (var phase in lp.Phases)
            {
                if (!grouped.TryGetValue(phase.Id, out var envs)) continue;

                phase.AutomaticDeploymentTargetIds = envs
                    .Where(e => e.TargetType == LifecyclePhaseEnvironmentTargetType.Automatic)
                    .Select(e => e.EnvironmentId).ToList();

                phase.OptionalDeploymentTargetIds = envs
                    .Where(e => e.TargetType == LifecyclePhaseEnvironmentTargetType.Optional)
                    .Select(e => e.EnvironmentId).ToList();
            }
        }
    }

    private LifecycleDetailDto BuildLifecycleDetailDto(Lifecycle lifecycle, List<LifecyclePhase> phases)
    {
        return new LifecycleDetailDto
        {
            Lifecycle = mapper.Map<LifeCycleDto>(lifecycle),
            Phases = mapper.Map<List<LifecyclePhaseDto>>(phases)
        };
    }

    private async Task InsertLifecyclePhaseEnvironmentsAsync(List<LifecyclePhaseModel> phaseModels, List<LifecyclePhase> phases, CancellationToken cancellationToken)
    {
        var phaseEnvironments = BuildLifecyclePhaseEnvironments(phaseModels, phases);
        if (phaseEnvironments.Count == 0) return;

        await lifeCycleDataProvider.AddPhaseEnvironmentsAsync(phaseEnvironments, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static List<LifecyclePhaseEnvironment> BuildLifecyclePhaseEnvironments(List<LifecyclePhaseModel> phaseModels, List<LifecyclePhase> phases)
    {
        var result = new List<LifecyclePhaseEnvironment>();

        for (var i = 0; i < phaseModels.Count && i < phases.Count; i++)
        {
            var model = phaseModels[i];
            var phaseId = phases[i].Id;

            result.AddRange(model.AutomaticDeploymentTargetIds.Select(envId => new LifecyclePhaseEnvironment
            {
                PhaseId = phaseId,
                EnvironmentId = envId,
                TargetType = LifecyclePhaseEnvironmentTargetType.Automatic
            }));

            result.AddRange(model.OptionalDeploymentTargetIds.Select(envId => new LifecyclePhaseEnvironment
            {
                PhaseId = phaseId,
                EnvironmentId = envId,
                TargetType = LifecyclePhaseEnvironmentTargetType.Optional
            }));
        }

        return result;
    }
}
