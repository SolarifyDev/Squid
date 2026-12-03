using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Requests.Deployments.Environment;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/environments")]
[CanonicalRoutes("2026-12-01")]
public class EnvironmentController : ControllerBase
{
    private readonly IMediator _mediator;

    public EnvironmentController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetEnvironmentAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateEnvironmentResponse))]
    public async Task<IActionResult> CreateEnvironmentAsync([FromBody] CreateEnvironmentCommand command)
    {
        var response = await _mediator.SendAsync<CreateEnvironmentCommand, CreateEnvironmentResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateEnvironmentResponse))]
    public async Task<IActionResult> UpdateEnvironmentAsync([FromBody] UpdateEnvironmentCommand command)
    {
        var response = await _mediator.SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteEnvironmentsResponse))]
    public async Task<IActionResult> DeleteEnvironmentsAsync([FromBody] DeleteEnvironmentsCommand command)
    {
        var response = await _mediator.SendAsync<DeleteEnvironmentsCommand, DeleteEnvironmentsResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{id:int}/protection")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateEnvironmentProtectionResponse))]
    public async Task<IActionResult> UpdateEnvironmentProtectionAsync([FromBody] UpdateEnvironmentProtectionCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateEnvironmentProtectionCommand, UpdateEnvironmentProtectionResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListEnvironmentsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetEnvironmentsResponse))]
    public async Task<IActionResult> GetEnvironmentsAsync([FromQuery] GetEnvironmentsRequest request)
    {
        var response = await _mediator.RequestAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListEnvironmentsResponse))]
    public async Task<IActionResult> ListEnvironmentsAsync([FromQuery] ListEnvironmentsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListEnvironmentsRequest, ListEnvironmentsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetEnvironmentResponse))]
    public async Task<IActionResult> GetEnvironmentAsync([FromQuery] GetEnvironmentRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetEnvironmentRequest, GetEnvironmentResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
