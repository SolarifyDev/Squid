using Squid.Api.Routing;
using Squid.Message.Requests.AiAgents;

namespace Squid.Api.Controllers;

/// <summary>
/// The contract an AI agent reads before it acts, canonical only: <c>api/v2/agents/context</c> (server, caller, spaces and their agent
/// policies), <c>api/v2/agents/operations</c> (search the operations it can call) and <c>api/v2/agents/operations/{operationId}</c> (how to call one).
/// </summary>
[ApiController]
[Route("api/agents")]
[CanonicalRoutes("2026-12-04")]
public class AgentController : ControllerBase
{
    private readonly IMediator _mediator;

    public AgentController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [CanonicalRoute("GET", "context")]
    [BindsAsMessage]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAgentContextResponse))]
    public async Task<IActionResult> GetAgentContextAsync(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetAgentContextRequest, GetAgentContextResponse>(new GetAgentContextRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "operations")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SearchOperationsResponse))]
    public async Task<IActionResult> SearchOperationsAsync([FromQuery] SearchOperationsRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "operations/{operationId}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DescribeOperationResponse))]
    public async Task<IActionResult> DescribeOperationAsync([FromQuery] DescribeOperationRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<DescribeOperationRequest, DescribeOperationResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
