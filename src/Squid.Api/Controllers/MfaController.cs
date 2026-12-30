using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.Account;

namespace Squid.Api.Controllers;

/// <summary>
/// Anonymous sign-in challenge endpoints for multi-step password change, two-factor enrollment, and second-factor verification
/// (<c>api/v2/mfa-challenges/*</c>). Every action requires a valid, single-use opaque challenge token issued by <c>POST /auth/login</c>.
/// </summary>
[ApiController]
[Route("api/mfa-challenges")]
[CanonicalRoutes("2026-12-22")]
public class MfaController(IMediator mediator) : ControllerBase
{
    [AllowAnonymous]
    [CanonicalRoute("POST", "password/complete")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CompletePasswordChangeChallengeResponse))]
    public async Task<IActionResult> CompletePasswordChangeChallengeAsync([FromBody] CompletePasswordChangeChallengeCommand command, CancellationToken cancellationToken)
    {
        var response = await mediator.SendAsync<CompletePasswordChangeChallengeCommand, CompletePasswordChangeChallengeResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [AllowAnonymous]
    [CanonicalRoute("POST", "enrollment/start")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(StartMfaEnrollmentResponse))]
    public async Task<IActionResult> StartMfaEnrollmentAsync([FromBody] StartMfaEnrollmentCommand command, CancellationToken cancellationToken)
    {
        var response = await mediator.SendAsync<StartMfaEnrollmentCommand, StartMfaEnrollmentResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [AllowAnonymous]
    [CanonicalRoute("POST", "enrollment/confirm")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ConfirmMfaEnrollmentResponse))]
    public async Task<IActionResult> ConfirmMfaEnrollmentAsync([FromBody] ConfirmMfaEnrollmentCommand command, CancellationToken cancellationToken)
    {
        var response = await mediator.SendAsync<ConfirmMfaEnrollmentCommand, ConfirmMfaEnrollmentResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [AllowAnonymous]
    [CanonicalRoute("POST", "verify")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(VerifyMfaChallengeResponse))]
    public async Task<IActionResult> VerifyMfaChallengeAsync([FromBody] VerifyMfaChallengeCommand command, CancellationToken cancellationToken)
    {
        var response = await mediator.SendAsync<VerifyMfaChallengeCommand, VerifyMfaChallengeResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }
}
