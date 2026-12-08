using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Process;
using Squid.Message.Enums;
using Squid.Message.Events.Deployments.Process;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Process;

public interface IDeploymentProcessService : IScopedDependency
{
    Task<DeploymentProcessCreatedEvent> CreateDeploymentProcessAsync(CreateDeploymentProcessCommand command, CancellationToken cancellationToken);
    
    Task<DeploymentProcessUpdatedEvent> UpdateDeploymentProcessAsync(UpdateDeploymentProcessCommand command, CancellationToken cancellationToken);
    
    Task DeleteDeploymentProcessAsync(int id, CancellationToken cancellationToken);
    
    Task<DeploymentProcessDto> GetDeploymentProcessByIdAsync(int id, CancellationToken cancellationToken);

    Task<DeploymentProcessDto> GetProjectDeploymentProcessAsync(
        GetDeploymentProcessRequest request,
        CancellationToken cancellationToken);

    Task<DeploymentProcessDto> GetDeploymentProcessAsync(
        GetDeploymentProcessRequest request,
        CancellationToken cancellationToken);
    
    Task<GetDeploymentProcessesResponse> GetDeploymentProcessesAsync(GetDeploymentProcessesRequest request, CancellationToken cancellationToken);

    Task<ListDeploymentProcessesResponse> ListDeploymentProcessesAsync(ListDeploymentProcessesRequest request, CancellationToken cancellationToken);
}

public class DeploymentProcessService : IDeploymentProcessService
{
    private readonly IDeploymentStepDataProvider _stepDataProvider;
    private readonly IDeploymentActionDataProvider _actionDataProvider;
    private readonly IDeploymentProcessDataProvider _processDataProvider;
    private readonly IDeploymentStepPropertyDataProvider _stepPropertyDataProvider;
    private readonly IDeploymentActionPropertyDataProvider _actionPropertyDataProvider;
    private readonly IMapper _mapper;
    private readonly Lazy<IAtRestSecretProtector> _protector;
    private readonly IProcessContextGuard _processContextGuard;

    public DeploymentProcessService(
        IMapper mapper,
        IDeploymentStepDataProvider stepDataProvider,
        IDeploymentActionDataProvider actionDataProvider,
        IDeploymentProcessDataProvider processDataProvider,
        IDeploymentStepPropertyDataProvider stepPropertyDataProvider,
        IDeploymentActionPropertyDataProvider actionPropertyDataProvider,
        Lazy<IAtRestSecretProtector> protector,
        IProcessContextGuard processContextGuard)
    {
        _mapper = mapper;
        _stepDataProvider = stepDataProvider;
        _actionDataProvider = actionDataProvider;
        _processDataProvider = processDataProvider;
        _stepPropertyDataProvider = stepPropertyDataProvider;
        _actionPropertyDataProvider = actionPropertyDataProvider;
        _protector = protector;
        _processContextGuard = processContextGuard;
    }

    public async Task<DeploymentProcessCreatedEvent> CreateDeploymentProcessAsync(CreateDeploymentProcessCommand command, CancellationToken cancellationToken)
    {
        var process = _mapper.Map<DeploymentProcess>(command);

        process.Version = await _processDataProvider
            .GetNextVersionAsync(command.ProjectId, cancellationToken)
            .ConfigureAwait(false);

        await _processDataProvider.AddDeploymentProcessAsync(process, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new DeploymentProcessCreatedEvent
        {
            DeploymentProcess = _mapper.Map<DeploymentProcessDto>(process)
        };
    }

    public async Task<DeploymentProcessUpdatedEvent> UpdateDeploymentProcessAsync(UpdateDeploymentProcessCommand command, CancellationToken cancellationToken)
    {
        var process = await _processDataProvider.GetDeploymentProcessByIdAsync(command.Id, cancellationToken).ConfigureAwait(false);
        if (process == null)
        {
            throw new DeploymentEntityNotFoundException("DeploymentProcess", command.Id);
        }

        if (process.ProcessKind != DeploymentProcessKind.ProjectDeployment || process.OwnerId.HasValue)
        {
            throw new ProcessContextMismatchException(
                $"DeploymentProcess {command.Id} is not a project deployment process.");
        }

        _mapper.Map(command, process);

        await _processDataProvider.UpdateDeploymentProcessAsync(process, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new DeploymentProcessUpdatedEvent
        {
            DeploymentProcess = _mapper.Map<DeploymentProcessDto>(process)
        };
    }

    public async Task DeleteDeploymentProcessAsync(int id, CancellationToken cancellationToken)
    {
        var process = await _processDataProvider.GetDeploymentProcessByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (process == null)
        {
            throw new DeploymentEntityNotFoundException("DeploymentProcess", id);
        }

        if (process.ProcessKind != DeploymentProcessKind.ProjectDeployment || process.OwnerId.HasValue)
        {
            throw new ProcessContextMismatchException(
                $"DeploymentProcess {id} is not a project deployment process.");
        }

        await _stepDataProvider.DeleteDeploymentStepsByProcessIdAsync(id, cancellationToken).ConfigureAwait(false);
        await _processDataProvider.DeleteDeploymentProcessAsync(process, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeploymentProcessDto> GetDeploymentProcessByIdAsync(int id, CancellationToken cancellationToken)
    {
        var process = await _processDataProvider.GetDeploymentProcessByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (process == null)
        {
            throw new DeploymentEntityNotFoundException("DeploymentProcess", id);
        }

        if (process.ProcessKind != DeploymentProcessKind.ProjectDeployment || process.OwnerId.HasValue)
        {
            throw new ProcessContextMismatchException(
                $"DeploymentProcess {id} is not a project deployment process.");
        }

        return await BuildDeploymentProcessDtoAsync(process, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeploymentProcessDto> GetProjectDeploymentProcessAsync(
        GetDeploymentProcessRequest request,
        CancellationToken cancellationToken)
    {
        var context = await _processContextGuard.ResolveProjectDeploymentAsync(
            request.Id,
            request.ProjectId,
            request.SpaceId,
            request.RunbookId,
            cancellationToken).ConfigureAwait(false);

        await _processContextGuard.EnsurePermissionAsync(
            context,
            write: false,
            cancellationToken).ConfigureAwait(false);

        var process = await _processDataProvider.GetDeploymentProcessByIdAsync(request.Id, cancellationToken).ConfigureAwait(false);
        if (process == null)
        {
            throw new DeploymentEntityNotFoundException("DeploymentProcess", request.Id);
        }

        if (process.ProcessKind != DeploymentProcessKind.ProjectDeployment || process.OwnerId.HasValue)
        {
            throw new ProcessContextMismatchException(
                $"DeploymentProcess {request.Id} is not a project deployment process.");
        }

        return await BuildDeploymentProcessDtoAsync(process, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeploymentProcessDto> GetDeploymentProcessAsync(
        GetDeploymentProcessRequest request,
        CancellationToken cancellationToken)
    {
        var process = await _processDataProvider.GetDeploymentProcessByIdAsync(request.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new DeploymentEntityNotFoundException("DeploymentProcess", request.Id);

        if (request.RunbookId.HasValue)
        {
            await _processContextGuard.ResolveForReadAsync(
                new ProcessContextRequest(
                    request.Id,
                    request.SpaceId,
                    request.ProjectId,
                    request.RunbookId),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // The legacy by-id read uses the named space for authorization in the mediator.
            // When a project context is supplied, also validate that context against the process.
            var context = await _processContextGuard.ResolveProjectDeploymentAsync(
                request.Id,
                request.ProjectId,
                request.ProjectId.HasValue ? request.SpaceId : null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await _processContextGuard.EnsurePermissionAsync(
                context,
                write: false,
                cancellationToken).ConfigureAwait(false);
        }

        if (!request.RunbookId.HasValue
            && (process.ProcessKind != DeploymentProcessKind.ProjectDeployment || process.OwnerId.HasValue))
        {
            throw new ProcessContextMismatchException(
                $"DeploymentProcess {request.Id} is not a project deployment process.");
        }

        return await BuildDeploymentProcessDtoAsync(process, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GetDeploymentProcessesResponse> GetDeploymentProcessesAsync(GetDeploymentProcessesRequest request, CancellationToken cancellationToken)
    {
        var (count, data) = await _processDataProvider.GetDeploymentProcessPagingAsync(
            request.SpaceId, request.ProjectId, request.PageIndex, request.PageSize, cancellationToken).ConfigureAwait(false);

        var processDtos = new List<DeploymentProcessDto>();

        foreach (var process in data)
        {
            var dto = await BuildDeploymentProcessDtoAsync(process, cancellationToken).ConfigureAwait(false);
            processDtos.Add(dto);
        }

        return new GetDeploymentProcessesResponse
        {
            Data = new GetDeploymentProcessesResponseData
            {
                Count = count,
                DeploymentProcesses = processDtos
            }
        };
    }

    public async Task<ListDeploymentProcessesResponse> ListDeploymentProcessesAsync(ListDeploymentProcessesRequest request, CancellationToken cancellationToken)
    {
        var page = await _processDataProvider.GetDeploymentProcessPageAsync(request.SpaceId!.Value, request.ProjectId, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);
        var items = new List<DeploymentProcessDto>();

        foreach (var process in page.Items)
            items.Add(await BuildDeploymentProcessDtoAsync(process, cancellationToken).ConfigureAwait(false));

        return new ListDeploymentProcessesResponse { Data = new PagedResult<DeploymentProcessDto> { Items = items, TotalCount = page.TotalCount } };
    }

    private async Task<DeploymentProcessDto> BuildDeploymentProcessDtoAsync(DeploymentProcess process, CancellationToken cancellationToken)
    {
        var processDto = _mapper.Map<DeploymentProcessDto>(process);

        var steps = await _stepDataProvider.GetDeploymentStepsByProcessIdAsync(process.Id, cancellationToken).ConfigureAwait(false);

        var stepIds = steps.Select(s => s.Id).ToList();

        var allStepProperties = await _stepPropertyDataProvider.GetDeploymentStepPropertiesByStepIdsAsync(stepIds, cancellationToken).ConfigureAwait(false);
        var stepPropertiesDict = allStepProperties.GroupBy(p => p.StepId).ToDictionary(g => g.Key, g => g.ToList());

        var allActions = await _actionDataProvider.GetDeploymentActionsByStepIdsAsync(stepIds, cancellationToken).ConfigureAwait(false);
        var actionsDict = allActions.GroupBy(a => a.StepId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var step in steps)
        {
            var stepDto = _mapper.Map<DeploymentStepDto>(step);

            var stepProperties = stepPropertiesDict.TryGetValue(step.Id, out var sps) ? sps : new List<DeploymentStepProperty>();
            stepDto.Properties = _mapper.Map<List<DeploymentStepPropertyDto>>(stepProperties);

            var actions = actionsDict.TryGetValue(step.Id, out var acts) ? acts : new List<DeploymentAction>();
            stepDto.Actions = new List<DeploymentActionDto>();

            foreach (var action in actions)
            {
                var actionDto = await MapActionWithRelatedDataAsync(action, cancellationToken).ConfigureAwait(false);
                stepDto.Actions.Add(actionDto);
            }

            processDto.Steps.Add(stepDto);
        }

        return processDto;
    }
    
    private async Task<DeploymentActionDto> MapActionWithRelatedDataAsync(DeploymentAction action, CancellationToken cancellationToken)
    {
        var actionDto = _mapper.Map<DeploymentActionDto>(action);

        var properties = await _actionPropertyDataProvider.GetDeploymentActionPropertiesByActionIdAsync(action.Id, cancellationToken).ConfigureAwait(false);
        actionDto.Properties = _mapper.Map<List<DeploymentActionPropertyDto>>(properties);
        SecretActionProperties.Mask(actionDto.Properties, _protector);

        return actionDto;
    }
}
