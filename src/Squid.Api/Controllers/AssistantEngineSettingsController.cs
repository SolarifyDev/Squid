using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Assistant;
using Squid.Message.Requests.Assistant;

namespace Squid.Api.Controllers;

/// <summary>
/// The administrator's switch for the assistant's engines other than the server's own model, <c>api/v2/assistant-engine-settings</c> (canonical only). Server-wide, so every action requires the <c>AdministerSystem</c> permission through the
/// <c>[RequiresPermission]</c> attribute of its message, like the model settings; it is separate from them: it needs no model connection and saving one never changes the other.
/// </summary>
[ApiController]
[Authorize]
[Route("api/assistant-engine-settings")]
[CanonicalRoutes("2026-12-16")]
public class AssistantEngineSettingsController(IMediator mediator) : ControllerBase
{
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAssistantEngineSettingsResponse))]
    public async Task<IActionResult> GetAssistantEngineSettingsAsync([FromQuery] GetAssistantEngineSettingsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAssistantEngineSettingsRequest, GetAssistantEngineSettingsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateAssistantEngineSettingsResponse))]
    public async Task<IActionResult> UpdateAssistantEngineSettingsAsync([FromBody] UpdateAssistantEngineSettingsCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<UpdateAssistantEngineSettingsCommand, UpdateAssistantEngineSettingsResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
