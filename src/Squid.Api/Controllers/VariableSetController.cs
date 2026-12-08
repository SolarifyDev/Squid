using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Requests.Deployments.Variable;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/variable-sets")]
[CanonicalRoutes("2026-12-01")]
public class VariableSetController : ControllerBase
{
    private readonly IMediator _mediator;

    public VariableSetController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetVariableSetDetailAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateVariableSetResponse))]
    public async Task<IActionResult> CreateVariableSetAsync([FromBody] CreateVariableSetCommand command)
    {
        var response = await _mediator.SendAsync<CreateVariableSetCommand, CreateVariableSetResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateVariableSetResponse))]
    public async Task<IActionResult> UpdateVariableSetAsync([FromBody] UpdateVariableSetCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListVariableSetsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetVariableSetsResponse))]
    public async Task<IActionResult> GetVariableSetsAsync([FromQuery] GetVariableSetsRequest request)
    {
        var response = await _mediator.RequestAsync<GetVariableSetsRequest, GetVariableSetsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListVariableSetsResponse))]
    public async Task<IActionResult> ListVariableSetsAsync([FromQuery] ListVariableSetsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListVariableSetsRequest, ListVariableSetsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("detail/{id:int}")]
    [SucceededBy(nameof(GetVariableSetDetailAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetVariableSetResponse))]
    public async Task<IActionResult> GetVariableSetAsync(int id)
    {
        var request = new GetVariableSetRequest { Id = id };
        var response = await _mediator.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetVariableSetDetailResponse))]
    public async Task<IActionResult> GetVariableSetDetailAsync([FromQuery] GetVariableSetDetailRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetVariableSetDetailRequest, GetVariableSetDetailResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteVariableSetResponse))]
    public async Task<IActionResult> DeleteVariableSetAsync([FromBody] DeleteVariableSetCommand command)
    {
        var response = await _mediator.SendAsync<DeleteVariableSetCommand, DeleteVariableSetResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }
}
