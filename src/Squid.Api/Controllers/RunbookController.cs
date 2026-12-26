using System.Net;
using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/runbooks")]
[CanonicalRoutes("2026-12-02")]
public class RunbookController : ControllerBase
{
    private readonly IMediator _mediator;

    public RunbookController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateRunbookResponse))]
    public async Task<IActionResult> CreateAsync(
        [FromBody] CreateRunbookCommand command,
        CancellationToken cancellationToken)
    {
        if (command != null && !command.HasExplicitSpaceId
            && Request?.Headers.TryGetValue(SpaceScopeHeaders.SpaceId, out var headerValues) == true
            && int.TryParse(headerValues.FirstOrDefault(), out var headerSpaceId))
            command.SpaceId = headerSpaceId;

        var response = await _mediator
            .SendAsync<CreateRunbookCommand, CreateRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbooksResponse))]
    public async Task<IActionResult> ListAsync(
        [FromQuery] GetRunbooksRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetRunbooksRequest, GetRunbooksResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookResponse))]
    public async Task<IActionResult> GetDetailAsync(
        [FromQuery] GetRunbookRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetRunbookRequest, GetRunbookResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateRunbookResponse))]
    public async Task<IActionResult> UpdateAsync(
        [FromBody] UpdateRunbookCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<UpdateRunbookCommand, UpdateRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{sourceRunbookId:int}/copies")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CopyRunbookResponse))]
    public async Task<IActionResult> CopyAsync(
        [FromBody] CopyRunbookCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<CopyRunbookCommand, CopyRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{id:int}/publications")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PublishRunbookResponse))]
    public async Task<IActionResult> PublishAsync(
        [FromBody] PublishRunbookCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<PublishRunbookCommand, PublishRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{id:int}/runs")]
    [ProducesResponseType(StatusCodes.Status202Accepted, Type = typeof(RunRunbookResponse))]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable, Type = typeof(RunRunbookResponse))]
    public async Task<IActionResult> RunAsync(
        [FromBody] RunRunbookCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<RunRunbookCommand, RunRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return response.Code == HttpStatusCode.ServiceUnavailable
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, response)
            : Accepted(response);
    }

    [CanonicalRoute("GET", "{id:int}/runs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookRunsResponse))]
    public async Task<IActionResult> ListRunsAsync(
        [FromQuery] GetRunbookRunsRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetRunbookRunsRequest, GetRunbookRunsResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "runs/{runId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookRunResponse))]
    public async Task<IActionResult> GetRunStatusAsync(
        [FromQuery] GetRunbookRunRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await _mediator
            .RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "runs/{runId:int}/logs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookRunLogsResponse))]
    public async Task<IActionResult> GetRunLogsAsync(
        [FromQuery] GetRunbookRunLogsRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await _mediator
            .RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "runs/{runId:int}/cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelRunbookRunResponse))]
    public async Task<IActionResult> CancelRunAsync(
        [FromBody] CancelRunbookRunCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<CancelRunbookRunCommand, CancelRunbookRunResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}/eligible-environments")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookEligibleEnvironmentsResponse))]
    public async Task<IActionResult> GetEligibleEnvironmentsAsync(
        [FromQuery] GetRunbookEligibleEnvironmentsRequest request,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                request,
                cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteRunbookResponse))]
    public async Task<IActionResult> DeleteAsync(
        [FromBody] DeleteRunbookCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<DeleteRunbookCommand, DeleteRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }
}
