using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Assistant;
using Squid.Message.Requests.Assistant;

namespace Squid.Api.Controllers;

/// <summary>
/// The assistant's model connection, <c>api/v2/assistant-model-settings</c>. Server-wide, so every action requires the <c>AdministerSystem</c> permission, enforced by
/// the <c>[RequiresPermission]</c> attribute on each command and request in the Mediator pipeline. The API key is never returned.
/// </summary>
[ApiController]
[Authorize]
[Route("api/assistant-model-settings")]
[CanonicalRoutes("2026-12-15")]
public class AssistantModelController(IMediator mediator) : ControllerBase
{
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAssistantModelSettingsResponse))]
    public async Task<IActionResult> GetAssistantModelSettingsAsync([FromQuery] GetAssistantModelSettingsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAssistantModelSettingsRequest, GetAssistantModelSettingsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateAssistantModelSettingsResponse))]
    public async Task<IActionResult> UpdateAssistantModelSettingsAsync([FromBody] UpdateAssistantModelSettingsCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<UpdateAssistantModelSettingsCommand, UpdateAssistantModelSettingsResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "formats")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListAssistantModelFormatsResponse))]
    public async Task<IActionResult> ListAssistantModelFormatsAsync([FromQuery] ListAssistantModelFormatsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListAssistantModelFormatsRequest, ListAssistantModelFormatsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests connection settings that need not be saved yet (the Test button on the form).</summary>
    [CanonicalRoute("POST", "connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestAssistantModelConnectionResponse))]
    public async Task<IActionResult> TestAssistantModelConnectionAsync([FromBody] TestAssistantModelConnectionCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<TestAssistantModelConnectionCommand, TestAssistantModelConnectionResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
