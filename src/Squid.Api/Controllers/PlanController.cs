using Squid.Api.Routing;
using Squid.Message.Commands.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/plans")]
[CanonicalRoutes("2026-12-03")]
public class PlanController : ControllerBase
{
    private readonly IMediator _mediator;

    public PlanController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreatePlanResponse))]
    public async Task<IActionResult> CreatePlanAsync([FromBody] CreatePlanRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<CreatePlanRequest, CreatePlanResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "apply")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ApplyPlanResponse))]
    public async Task<IActionResult> ApplyPlanAsync([FromBody] ApplyPlanCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ApplyPlanCommand, ApplyPlanResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "approvals/pending")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListPendingPlanApprovalsResponse))]
    public async Task<IActionResult> ListPendingPlanApprovalsAsync([FromQuery] ListPendingPlanApprovalsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListPendingPlanApprovalsRequest, ListPendingPlanApprovalsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{planId}/approve")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ApprovePlanResponse))]
    public async Task<IActionResult> ApprovePlanAsync([FromBody] ApprovePlanCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ApprovePlanCommand, ApprovePlanResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{planId}/reject")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RejectPlanResponse))]
    public async Task<IActionResult> RejectPlanAsync([FromBody] RejectPlanCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<RejectPlanCommand, RejectPlanResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
