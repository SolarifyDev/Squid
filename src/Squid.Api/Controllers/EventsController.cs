using Squid.Api.Routing;
using Squid.Message.Requests.Events;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/events")]
[CanonicalRoutes("2026-12-01")]
public class EventsController : ControllerBase
{
    private readonly IMediator _mediator;

    public EventsController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListEventsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetEventsResponse))]
    public async Task<IActionResult> GetEventsAsync([FromQuery] GetEventsRequest request)
    {
        var response = await _mediator.RequestAsync<GetEventsRequest, GetEventsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListEventsResponse))]
    public async Task<IActionResult> ListEventsAsync([FromQuery] ListEventsRequest request)
    {
        var response = await _mediator.RequestAsync<ListEventsRequest, ListEventsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }
}
