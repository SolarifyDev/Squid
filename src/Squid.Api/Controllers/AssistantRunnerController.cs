using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Assistant;
using Squid.Message.Requests.Assistant;

namespace Squid.Api.Controllers;

/// <summary>
/// A person's own paired computers, <c>api/v2/assistant-runners</c> (canonical only): the one-time code that pairs a computer, the computers listed, one removed. Signed in as a person; another person's computer is answered 404. The runner's own protocol
/// (exchanging the code, asking for work) is not here: see <c>AssistantRunnerEndpoints</c>.
/// </summary>
[ApiController]
[Authorize]
[Route("api/assistant-runners")]
[CanonicalRoutes("2026-12-16")]
public class AssistantRunnerController(IMediator mediator) : ControllerBase
{
    /// <summary>Makes a pairing code that works once, for ten minutes. An earlier code of the caller stops working.</summary>
    [CanonicalRoute("POST", "pairings")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateAssistantRunnerPairingResponse))]
    public async Task<IActionResult> CreateAssistantRunnerPairingAsync([FromBody] CreateAssistantRunnerPairingCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CreateAssistantRunnerPairingCommand, CreateAssistantRunnerPairingResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListAssistantRunnersResponse))]
    public async Task<IActionResult> ListAssistantRunnersAsync([FromQuery] ListAssistantRunnersRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListAssistantRunnersRequest, ListAssistantRunnersResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Removes the computer at once: its token stops working and its runs in progress end as failed; 404 when it is not the caller's.</summary>
    [CanonicalRoute("DELETE", "{runnerId}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteAssistantRunnerResponse))]
    public async Task<IActionResult> DeleteAssistantRunnerAsync([FromQuery] DeleteAssistantRunnerCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeleteAssistantRunnerCommand, DeleteAssistantRunnerResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
