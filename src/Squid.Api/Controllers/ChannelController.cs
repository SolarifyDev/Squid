using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Requests.Deployments.Channel;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/channels")]
[CanonicalRoutes("2026-12-01")]
public class ChannelController : ControllerBase
{
    private readonly IMediator _mediator;

    public ChannelController(IMediator mediator)
    {
        _mediator = mediator;
    }
    
    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetChannelAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateChannelResponse))]
    public async Task<IActionResult> CreateChannelAsync([FromBody] CreateChannelCommand command)
    {
        var response = await _mediator.SendAsync<CreateChannelCommand, CreateChannelResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateChannelResponse))]
    public async Task<IActionResult> UpdateChannelAsync([FromBody] UpdateChannelCommand command)
    {
        var response = await _mediator.SendAsync<UpdateChannelCommand, UpdateChannelResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteChannelsResponse))]
    public async Task<IActionResult> DeleteChannelsAsync([FromBody] DeleteChannelsCommand command)
    {
        var response = await _mediator.SendAsync<DeleteChannelsCommand, DeleteChannelsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpGet("list")]
    [SucceededBy(nameof(ListChannelsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetChannelsResponse))]
    public async Task<IActionResult> GetChannelsAsync([FromQuery] GetChannelsRequest request)
    {
        var response = await _mediator.RequestAsync<GetChannelsRequest, GetChannelsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListChannelsResponse))]
    public async Task<IActionResult> ListChannelsAsync([FromQuery] ListChannelsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListChannelsRequest, ListChannelsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetChannelResponse))]
    public async Task<IActionResult> GetChannelAsync([FromQuery] GetChannelRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetChannelRequest, GetChannelResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
