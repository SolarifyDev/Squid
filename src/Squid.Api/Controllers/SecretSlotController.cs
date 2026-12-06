using System.Text;
using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Secrets;
using Squid.Message.Requests.Secrets;

namespace Squid.Api.Controllers;

/// <summary>
/// Secret slots, <c>api/v2/secret-slots</c>: a value a person enters for a plan their AI agent previewed, so it never passes through the agent.
/// Only the slot's owner reads it (label, purpose, state; never the value) and only a person enters it: the JSON route serves the
/// <c>/secrets/&lt;slotId&gt;</c> page, the raw route a command line that pipes the value in (<c>op read … | curl --data-binary @- …</c>).
/// The page shows <c>target</c>, the server's own wording of where the value goes, next to the agent's label. A reveal slot (<c>kind</c> 2) goes
/// the other way: the page shows the person, once, a value their AI agent's call produced.
/// </summary>
[ApiController]
[Authorize]
[Route("api/secret-slots")]
[CanonicalRoutes("2026-12-04")]
public class SecretSlotController(IMediator mediator) : ControllerBase
{
    [CanonicalRoute("GET", "{slotId}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetSecretSlotResponse))]
    public async Task<IActionResult> GetSecretSlotAsync([FromQuery] GetSecretSlotRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetSecretSlotRequest, GetSecretSlotResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{slotId}/value")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SaveSecretSlotValueResponse))]
    public async Task<IActionResult> SaveSecretSlotValueAsync([FromBody] SaveSecretSlotValueCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<SaveSecretSlotValueCommand, SaveSecretSlotValueResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// A reveal slot's value, for the person who owns it to view once on the <c>/secrets/&lt;slotId&gt;</c> page: a value an AI agent's call
    /// produced that the agent never saw (a new API key). Only a person signed in interactively; a second reveal is refused.
    /// </summary>
    [CanonicalRoute("POST", "{slotId}/reveal")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RevealSecretSlotValueResponse))]
    public async Task<IActionResult> RevealSecretSlotValueAsync([FromBody] RevealSecretSlotValueCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<RevealSecretSlotValueCommand, RevealSecretSlotValueResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// The request body, as UTF-8 text, is the value, for a command line that pipes it in. Exactly one trailing line break (<c>\n</c> or
    /// <c>\r\n</c>, which <c>echo</c> and most secret managers add) is removed; nothing else is trimmed.
    /// </summary>
    [CanonicalRoute("PUT", "{slotId}/value/raw")]
    [Consumes("text/plain", "application/octet-stream")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SaveSecretSlotValueResponse))]
    public async Task<IActionResult> SaveSecretSlotRawValueAsync([FromRoute] string slotId, CancellationToken ct)
    {
        var command = new SaveSecretSlotValueCommand { SlotId = slotId, Value = await ReadBodyAsync(ct).ConfigureAwait(false) };
        var response = await mediator.SendAsync<SaveSecretSlotValueCommand, SaveSecretSlotValueResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    // At most a few characters past the limit are read (enough that a cut-off body is still too long once a line break is removed), so an
    // oversized body fails validation without being held whole.
    private async Task<string> ReadBodyAsync(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var buffer = new char[SaveSecretSlotValueCommand.MaxValueLength + 3];
        var read = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);

        return WithoutOneTrailingLineBreak(new string(buffer, 0, read));
    }

    private static string WithoutOneTrailingLineBreak(string text) => text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text.EndsWith('\n') ? text[..^1] : text;
}
