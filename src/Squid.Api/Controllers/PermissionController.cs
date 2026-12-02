using Squid.Api.Routing;
using Squid.Message.Requests.Authorization;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/permissions")]
[CanonicalRoutes("2026-12-02")]
public class PermissionController : ControllerBase
{
    private readonly IMediator _mediator;

    public PermissionController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("all")]
    [SucceededBy(nameof(ListPermissionsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPermissionsResponse))]
    public async Task<IActionResult> GetAllAsync()
    {
        var response = await _mediator.RequestAsync<GetPermissionsRequest, GetPermissionsResponse>(new GetPermissionsRequest()).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("me")]
    [SucceededBy(typeof(UserController), nameof(UserController.GetMyPermissionsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMyPermissionsResponse))]
    public async Task<IActionResult> GetMyPermissionsAsync()
    {
        var response = await _mediator.RequestAsync<GetMyPermissionsRequest, GetMyPermissionsResponse>(new GetMyPermissionsRequest()).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListPermissionsResponse))]
    public async Task<IActionResult> ListPermissionsAsync([FromQuery] ListPermissionsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListPermissionsRequest, ListPermissionsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
