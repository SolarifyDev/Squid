using Squid.Api.Routing;
using Squid.Message.Requests.ResourceTypes;

namespace Squid.Api.Controllers;

/// <summary>
/// The resource type catalogs, canonical only: <c>api/v2/resource-types/{kind}</c> (<c>accounts</c>, <c>feeds</c>): each type's fields, which are
/// required and which are secret; <c>?type=</c> narrows it to one type. 404 for an unknown kind or type. Any signed-in caller, in no particular space.
/// </summary>
[ApiController]
[Route("api/resource-types")]
[CanonicalRoutes("2026-12-06")]
public class ResourceTypeController : ControllerBase
{
    private readonly IMediator _mediator;

    public ResourceTypeController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("GET", "{kind}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetResourceTypesResponse))]
    public async Task<IActionResult> GetResourceTypesAsync([FromQuery] GetResourceTypesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetResourceTypesRequest, GetResourceTypesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
