using Squid.Core.Services.Deployments.Environments.Exceptions;
using Squid.Core.Services.Events;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Enums.Events;
using Squid.Message.Events.Deployments.Environment;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Response;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Deployments.Environments;

public interface IEnvironmentService : IScopedDependency
{
    Task<EnvironmentCreatedEvent> CreateEnvironmentAsync(CreateEnvironmentCommand command, CancellationToken cancellationToken);

    Task<EnvironmentUpdatedEvent> UpdateEnvironmentAsync(UpdateEnvironmentCommand command, CancellationToken cancellationToken);

    Task<EnvironmentDeletedEvent> DeleteEnvironmentsAsync(DeleteEnvironmentsCommand command, CancellationToken cancellationToken);

    Task<GetEnvironmentsResponse> GetEnvironmentsAsync(GetEnvironmentsRequest request, CancellationToken cancellationToken);

    Task<ListEnvironmentsResponse> ListEnvironmentsAsync(ListEnvironmentsRequest request, CancellationToken cancellationToken);

    Task<GetEnvironmentResponse> GetEnvironmentAsync(GetEnvironmentRequest request, CancellationToken cancellationToken);

    /// <summary>Marks the environment of the request space protected or unprotected; a change is recorded as an EnvironmentProtectionChanged event, a repeat of the current value changes and records nothing.</summary>
    Task<EnvironmentDto> UpdateEnvironmentProtectionAsync(UpdateEnvironmentProtectionCommand command, CancellationToken cancellationToken);
}

public class EnvironmentService(IMapper mapper, IEnvironmentDataProvider environmentDataProvider, IEventService eventService)
    : IEnvironmentService
{
    public async Task<EnvironmentCreatedEvent> CreateEnvironmentAsync(CreateEnvironmentCommand command, CancellationToken cancellationToken)
    {
        var environment = mapper.Map<DeploymentEnvironment>(command);

        await environmentDataProvider.AddEnvironmentAsync(environment, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new EnvironmentCreatedEvent
        {
            Data = mapper.Map<EnvironmentDto>(environment)
        };
    }

    public async Task<EnvironmentUpdatedEvent> UpdateEnvironmentAsync(UpdateEnvironmentCommand command, CancellationToken cancellationToken)
    {
        var environments = await environmentDataProvider.GetEnvironmentsByIdsAsync(new List<int> { command.Id }, cancellationToken).ConfigureAwait(false);

        var entity = environments.FirstOrDefault();

        if (entity == null)
            throw new EnvironmentNotFoundException(command.Id);

        mapper.Map(command, entity);

        await environmentDataProvider.UpdateEnvironmentAsync(entity, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new EnvironmentUpdatedEvent
        {
            Data = mapper.Map<EnvironmentDto>(entity)
        };
    }

    public async Task<EnvironmentDeletedEvent> DeleteEnvironmentsAsync(DeleteEnvironmentsCommand command, CancellationToken cancellationToken)
    {
        var environments = await environmentDataProvider.GetEnvironmentsByIdsAsync(command.Ids, cancellationToken).ConfigureAwait(false);

        await environmentDataProvider.DeleteEnvironmentsAsync(environments, cancellationToken: cancellationToken).ConfigureAwait(false);

        var environmentIds = environments.Select(f => f.Id).ToList();
        var failIds = command.Ids.Except(environmentIds).ToList();

        return new EnvironmentDeletedEvent
        {
            Data = new DeleteEnvironmentsResponseData
            {
                FailIds = failIds
            }
        };
    }

    public async Task<GetEnvironmentsResponse> GetEnvironmentsAsync(GetEnvironmentsRequest request, CancellationToken cancellationToken)
    {
        var (count, data) = await environmentDataProvider.GetEnvironmentPagingAsync(request.SpaceId, request.PageIndex, request.PageSize, cancellationToken).ConfigureAwait(false);

        return new GetEnvironmentsResponse
        {
            Data = new GetEnvironmentsResponseData
            {
                Count = count,
                Environments = mapper.Map<List<EnvironmentDto>>(data)
            }
        };
    }

    public async Task<ListEnvironmentsResponse> ListEnvironmentsAsync(ListEnvironmentsRequest request, CancellationToken cancellationToken)
    {
        var page = await environmentDataProvider.GetEnvironmentPageAsync(request.SpaceId!.Value, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);

        return new ListEnvironmentsResponse { Data = new PagedResult<EnvironmentDto> { Items = mapper.Map<List<EnvironmentDto>>(page.Items), TotalCount = page.TotalCount } };
    }

    public async Task<GetEnvironmentResponse> GetEnvironmentAsync(GetEnvironmentRequest request, CancellationToken cancellationToken)
    {
        var environment = await environmentDataProvider.GetEnvironmentByIdInSpaceAsync(request.Id, request.SpaceId!.Value, cancellationToken).ConfigureAwait(false) ?? throw new EnvironmentNotFoundException(request.Id);

        return new GetEnvironmentResponse { Data = mapper.Map<EnvironmentDto>(environment) };
    }

    public async Task<EnvironmentDto> UpdateEnvironmentProtectionAsync(UpdateEnvironmentProtectionCommand command, CancellationToken cancellationToken)
    {
        var environment = await environmentDataProvider.GetEnvironmentByIdInSpaceAsync(command.Id, command.SpaceId, cancellationToken).ConfigureAwait(false) ?? throw new EnvironmentNotFoundException(command.Id);

        if (environment.IsProtected == command.IsProtected) return mapper.Map<EnvironmentDto>(environment);

        await eventService.RecordAsync(BuildProtectionChangedEvent(environment, command.IsProtected), cancellationToken).ConfigureAwait(false);

        environment.IsProtected = command.IsProtected;

        await environmentDataProvider.UpdateEnvironmentAsync(environment, cancellationToken: cancellationToken).ConfigureAwait(false);

        return mapper.Map<EnvironmentDto>(environment);
    }

    // A protection change is a governance decision with its own category, so the history can single it out; the save itself is also recorded as DocumentModified by the generic document audit.
    private static RecordEventRequest BuildProtectionChangedEvent(DeploymentEnvironment environment, bool isProtected) => new()
    {
        Category = EventCategory.EnvironmentProtectionChanged,
        SpaceId = environment.SpaceId,
        EnvironmentId = environment.Id,
        DocumentId = environment.Id,
        References = new DocumentEventReferences
        {
            DocumentType = "Environment",
            Name = environment.Name,
            DocumentId = environment.Id,
            Changes = [new DocumentFieldChange { Field = nameof(DeploymentEnvironment.IsProtected), OldValue = Format(environment.IsProtected), NewValue = Format(isProtected) }]
        }
    };

    private static string Format(bool value) => value ? "true" : "false";
}
