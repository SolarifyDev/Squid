using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Interruption;
using Squid.Message.Requests.Deployments.Interruption;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api")]
[CanonicalRoutes("2026-12-01")]
public class InterruptionController : ControllerBase
{
    private readonly IMediator _mediator;

    public InterruptionController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("tasks/{taskId:int}/interruptions")]
    [SucceededBy(nameof(ListTaskInterruptionsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPendingInterruptionsResponse))]
    public async Task<IActionResult> GetPendingInterruptionsAsync(int taskId)
    {
        var response = await _mediator.RequestAsync<GetPendingInterruptionsRequest, GetPendingInterruptionsResponse>(
            new GetPendingInterruptionsRequest { ServerTaskId = taskId }).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "tasks/{taskId:int}/interruptions")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListTaskInterruptionsResponse))]
    public async Task<IActionResult> ListTaskInterruptionsAsync([FromQuery] ListTaskInterruptionsRequest request)
    {
        var response = await _mediator.RequestAsync<ListTaskInterruptionsRequest, ListTaskInterruptionsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPut("interruptions/{id:int}/responsible")]
    [CanonicalRoute("POST", "interruptions/{id:int}/responsibility")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TakeResponsibilityResponse))]
    public async Task<IActionResult> TakeResponsibilityAsync(int id, [FromBody] TakeResponsibilityCommand command)
    {
        command.InterruptionId = id;

        var response = await _mediator.SendAsync<TakeResponsibilityCommand, TakeResponsibilityResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("interruptions/{id:int}/submit")]
    [CanonicalRoute("POST", "interruptions/{id:int}/submission")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SubmitInterruptionResponse))]
    public async Task<IActionResult> SubmitInterruptionAsync(int id, [FromBody] SubmitInterruptionCommand command)
    {
        command.InterruptionId = id;

        var response = await _mediator.SendAsync<SubmitInterruptionCommand, SubmitInterruptionResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
}
