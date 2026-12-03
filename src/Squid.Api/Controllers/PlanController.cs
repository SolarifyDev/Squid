using Squid.Api.Routing;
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
}
