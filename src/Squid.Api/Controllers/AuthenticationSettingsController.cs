using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Authentication;
using Squid.Message.Requests.Authentication;

namespace Squid.Api.Controllers;

/// <summary>
/// Instance-wide interactive authentication and two-factor enforcement settings, <c>api/v2/authentication-settings</c> (canonical only).
/// Server-wide administration: every action requires <c>AdministerSystem</c> through its message's <c>[RequiresPermission]</c> attribute,
/// and updates require an interactive human session (<c>[InteractiveSessionOnly]</c>, <c>[HumanOnly]</c>) with active operator MFA verification.
/// </summary>
[ApiController]
[Authorize]
[Route("api/authentication-settings")]
[CanonicalRoutes("2026-12-22")]
public class AuthenticationSettingsController(IMediator mediator) : ControllerBase
{
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAuthenticationSettingsResponse))]
    public async Task<IActionResult> GetAuthenticationSettingsAsync([FromQuery] GetAuthenticationSettingsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAuthenticationSettingsRequest, GetAuthenticationSettingsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateAuthenticationSettingsResponse))]
    public async Task<IActionResult> UpdateAuthenticationSettingsAsync([FromBody] UpdateAuthenticationSettingsCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<UpdateAuthenticationSettingsCommand, UpdateAuthenticationSettingsResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
