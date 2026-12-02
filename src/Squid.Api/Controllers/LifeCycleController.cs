using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.LifeCycle;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/lifecycles")]
[CanonicalRoutes("2026-12-01")]
public class LifeCycleController : ControllerBase
{
    private readonly IMediator _mediator;

    public LifeCycleController(IMediator mediator)
    {
        _mediator = mediator;
    }
    
    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetLifecycleDetailAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateLifeCycleResponse))]
    public async Task<IActionResult> CreateLifeCycleAsync([FromBody] CreateLifeCycleCommand command)
    {
        var response = await _mediator.SendAsync<CreateLifeCycleCommand, CreateLifeCycleResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateLifeCycleResponse))]
    public async Task<IActionResult> UpdateLifeCycleAsync([FromBody] UpdateLifeCycleCommand command)
    {
        var response = await _mediator.SendAsync<UpdateLifeCycleCommand, UpdateLifeCycleResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteLifeCyclesResponse))]
    public async Task<IActionResult> DeleteLifeCyclesAsync([FromBody] DeleteLifeCyclesCommand command)
    {
        var response = await _mediator.SendAsync<DeleteLifeCyclesCommand, DeleteLifeCyclesResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
    
    [HttpGet("list")]
    [SucceededBy(nameof(ListLifecyclesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetLifeCycleResponse))]
    public async Task<IActionResult> GetLifeCyclesAsync([FromQuery] GetLifecycleRequest request)
    {
        var response = await _mediator.RequestAsync<GetLifecycleRequest, GetLifeCycleResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListLifecyclesResponse))]
    public async Task<IActionResult> ListLifecyclesAsync([FromQuery] ListLifecyclesRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListLifecyclesRequest, ListLifecyclesResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetLifecycleDetailResponse))]
    public async Task<IActionResult> GetLifecycleDetailAsync([FromQuery] GetLifecycleDetailRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetLifecycleDetailRequest, GetLifecycleDetailResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
