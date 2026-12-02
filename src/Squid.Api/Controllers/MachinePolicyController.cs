using Squid.Api.Routing;
using Squid.Message.Commands.Machine;
using Squid.Message.Requests.Machines;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/machine-policies")]
[CanonicalRoutes("2026-12-01")]
public class MachinePolicyController : ControllerBase
{
    private readonly IMediator _mediator;

    public MachinePolicyController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListMachinePoliciesAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMachinePoliciesResponse))]
    public async Task<IActionResult> GetMachinePoliciesAsync(CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetMachinePoliciesRequest, GetMachinePoliciesResponse>(new GetMachinePoliciesRequest(), ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListMachinePoliciesResponse))]
    public async Task<IActionResult> ListMachinePoliciesAsync([FromQuery] ListMachinePoliciesRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<ListMachinePoliciesRequest, ListMachinePoliciesResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}")]
    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMachinePolicyResponse))]
    public async Task<IActionResult> GetMachinePolicyAsync(int id, CancellationToken ct)
    {
        var request = new GetMachinePolicyRequest { Id = id };
        var response = await _mediator.RequestAsync<GetMachinePolicyRequest, GetMachinePolicyResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("save")]
    [SucceededBy(nameof(CreateMachinePolicyAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SaveMachinePolicyResponse))]
    public async Task<IActionResult> SaveMachinePolicyAsync([FromBody] SaveMachinePolicyCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<SaveMachinePolicyCommand, SaveMachinePolicyResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "", CreatedAt = nameof(GetMachinePolicyAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateMachinePolicyResponse))]
    public async Task<IActionResult> CreateMachinePolicyAsync([FromBody] CreateMachinePolicyCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<CreateMachinePolicyCommand, CreateMachinePolicyResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateMachinePolicyResponse))]
    public async Task<IActionResult> UpdateMachinePolicyAsync([FromBody] UpdateMachinePolicyCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<UpdateMachinePolicyCommand, UpdateMachinePolicyResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteMachinePolicyResponse))]
    public async Task<IActionResult> DeleteMachinePolicyAsync([FromBody] DeleteMachinePolicyCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<DeleteMachinePolicyCommand, DeleteMachinePolicyResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
