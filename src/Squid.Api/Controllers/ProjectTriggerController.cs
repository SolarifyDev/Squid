using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/project-triggers")]
[CanonicalRoutes("2026-11-30")]
public class ProjectTriggerController : ControllerBase
{
    private readonly IMediator _mediator;

    public ProjectTriggerController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateProjectTriggerResponse))]
    public async Task<IActionResult> CreateProjectTriggerAsync([FromBody] CreateProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<CreateProjectTriggerCommand, CreateProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{triggerId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateProjectTriggerResponse))]
    public async Task<IActionResult> UpdateProjectTriggerAsync([FromBody] UpdateProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateProjectTriggerCommand, UpdateProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{triggerId:int}/enable")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(EnableProjectTriggerResponse))]
    public async Task<IActionResult> EnableProjectTriggerAsync([FromBody] EnableProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<EnableProjectTriggerCommand, EnableProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{triggerId:int}/disable")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DisableProjectTriggerResponse))]
    public async Task<IActionResult> DisableProjectTriggerAsync([FromBody] DisableProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DisableProjectTriggerCommand, DisableProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("DELETE", "{triggerId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteProjectTriggerResponse))]
    public async Task<IActionResult> DeleteProjectTriggerAsync([FromQuery] DeleteProjectTriggerCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DeleteProjectTriggerCommand, DeleteProjectTriggerResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggersResponse))]
    public async Task<IActionResult> GetProjectTriggersAsync([FromQuery] GetProjectTriggersRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggersRequest, GetProjectTriggersResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{triggerId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerResponse))]
    public async Task<IActionResult> GetProjectTriggerAsync([FromQuery] GetProjectTriggerRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerRequest, GetProjectTriggerResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{triggerId:int}/history")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerHistoryResponse))]
    public async Task<IActionResult> GetProjectTriggerHistoryAsync([FromQuery] GetProjectTriggerHistoryRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerHistoryRequest, GetProjectTriggerHistoryResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "time-zones")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerTimeZonesResponse))]
    public async Task<IActionResult> GetProjectTriggerTimeZonesAsync([FromQuery] GetProjectTriggerTimeZonesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerTimeZonesRequest, GetProjectTriggerTimeZonesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "types")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetProjectTriggerTypesResponse))]
    public async Task<IActionResult> GetProjectTriggerTypesAsync([FromQuery] GetProjectTriggerTypesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetProjectTriggerTypesRequest, GetProjectTriggerTypesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
