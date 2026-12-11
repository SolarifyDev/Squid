using Squid.Api.Routing;
using Squid.Message.Commands.AiAgents;
using Squid.Message.Requests.AiAgents;

namespace Squid.Api.Controllers;

/// <summary>What AI agents may do in the space named by X-Space-Id: <c>api/v2/spaces/agent-policy</c>, a setting of that space.</summary>
[ApiController]
[Route("api/spaces/agent-policy")]
[CanonicalRoutes("2026-12-03")]
public class AgentPolicyController : ControllerBase
{
    private readonly IMediator _mediator;

    public AgentPolicyController(IMediator mediator)
    {
        _mediator = mediator;
    }

    // The space is taken from X-Space-Id only, where it is checked against the caller's membership.
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetSpaceAgentPolicyResponse))]
    public async Task<IActionResult> GetSpaceAgentPolicyAsync(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetSpaceAgentPolicyRequest, GetSpaceAgentPolicyResponse>(new GetSpaceAgentPolicyRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateSpaceAgentPolicyResponse))]
    public async Task<IActionResult> UpdateSpaceAgentPolicyAsync([FromBody] UpdateSpaceAgentPolicyCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateSpaceAgentPolicyCommand, UpdateSpaceAgentPolicyResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
