using Squid.Api.Routing;
using Squid.Message.Requests.Deployments.ActionTypes;

namespace Squid.Api.Controllers;

/// <summary>
/// The step-type catalog, canonical only: <c>api/v2/action-types</c> (the Supported types, one line each) and <c>api/v2/action-types/{type}</c>
/// (one type's properties and example; 404 for an unknown or Reserved type). Any signed-in caller, in no particular space.
/// </summary>
[ApiController]
[Route("api/action-types")]
[CanonicalRoutes("2026-12-04")]
public class ActionTypeController : ControllerBase
{
    private readonly IMediator _mediator;

    public ActionTypeController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListActionTypesResponse))]
    public async Task<IActionResult> ListActionTypesAsync([FromQuery] ListActionTypesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListActionTypesRequest, ListActionTypesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{type}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetActionTypeResponse))]
    public async Task<IActionResult> GetActionTypeAsync([FromQuery] GetActionTypeRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetActionTypeRequest, GetActionTypeResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
