using System.Net;
using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.Message.Response;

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

    [HttpPost("create")]
    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateRunbookResponse))]
    public async Task<IActionResult> CreateAsync(
        [FromBody] CreateRunbookCommand command,
        CancellationToken cancellationToken)
    {
        var response = await _mediator
            .SendAsync<CreateRunbookCommand, CreateRunbookResponse>(command, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListRunbooksAsync))]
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

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SquidResponse<PagedResult<RunbookDto>>))]
    public async Task<IActionResult> ListRunbooksAsync([FromQuery] GetRunbooksRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator
            .RequestAsync<GetRunbooksRequest, GetRunbooksResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        if (response.Data == null) return Ok(response);

        return Ok(new SquidResponse<PagedResult<RunbookDto>>
        {
            Code = response.Code,
            Msg = response.Msg,
            Data = new PagedResult<RunbookDto> { Items = response.Data.Runbooks, TotalCount = response.Data.Count }
        });
    }

    [HttpGet("detail/{id:int}")]
    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookResponse))]
    public async Task<IActionResult> GetDetailAsync(
        int id,
        [FromQuery] int? projectId,
        [FromQuery] int? spaceId,
        CancellationToken cancellationToken)
    {
        var request = new GetRunbookRequest
        {
            Id = id,
            ProjectId = projectId ?? 0,
            SpaceId = spaceId
        };
        var response = await _mediator
            .RequestAsync<GetRunbookRequest, GetRunbookResponse>(request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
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

    [HttpPost("copy")]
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

    [HttpPost("publish")]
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

    [HttpPost("run")]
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

    [HttpGet("runs/list/{id:int}")]
    [CanonicalRoute("GET", "{id:int}/runs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookRunsResponse))]
    public async Task<IActionResult> ListRunsAsync(
        int id, [FromQuery] GetRunbookRunsRequest request, CancellationToken cancellationToken)
    {
        request.Id = id;
        var response = await _mediator.RequestAsync<GetRunbookRunsRequest, GetRunbookRunsResponse>(
            request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("runs/{runId:int}")]
    [CanonicalRoute("GET", "runs/{runId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookRunResponse))]
    public async Task<IActionResult> GetRunStatusAsync(int runId, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
            new GetRunbookRunRequest { RunId = runId }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("runs/{runId:int}/logs")]
    [CanonicalRoute("GET", "runs/{runId:int}/logs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookRunLogsResponse))]
    public async Task<IActionResult> GetRunLogsAsync(int runId, [FromQuery] long? afterSequenceNumber,
        [FromQuery] int? take, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
            new GetRunbookRunLogsRequest { RunId = runId, AfterSequenceNumber = afterSequenceNumber, Take = take },
            cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "runs/{runId:int}/cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelRunbookRunResponse))]
    public async Task<IActionResult> CancelRunAsync(int runId, [FromQuery] int? spaceId, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<CancelRunbookRunCommand, CancelRunbookRunResponse>(
            new CancelRunbookRunCommand { RunId = runId, SpaceId = spaceId }, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("eligible-environments/{id:int}")]
    [CanonicalRoute("GET", "{id:int}/eligible-environments")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetRunbookEligibleEnvironmentsResponse))]
    public async Task<IActionResult> GetEligibleEnvironmentsAsync(
        int id,
        [FromQuery] int projectId,
        [FromQuery] int? spaceId,
        CancellationToken cancellationToken)
    {
        var request = new GetRunbookEligibleEnvironmentsRequest
        {
            Id = id,
            ProjectId = projectId,
            SpaceId = spaceId
        };
        var response = await _mediator
            .RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                request, cancellationToken)
            .ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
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
