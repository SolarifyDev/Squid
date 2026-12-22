using System.Net;
using System.Security.Claims;
using Squid.Api.Routing;
using Squid.Message.Commands.Account;
using Squid.Message.Requests.Account;
using Squid.Message.Requests.Authorization;
using Squid.Message.Response;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/users")]
[CanonicalRoutes("2026-11-29")]
public class UserController : ControllerBase
{
    private readonly IMediator _mediator;

    public UserController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListUsersAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetUsersResponse))]
    public async Task<IActionResult> GetAllAsync()
    {
        var response = await _mediator.RequestAsync<GetUsersRequest, GetUsersResponse>(new GetUsersRequest()).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateUserResponse))]
    public async Task<IActionResult> CreateAsync([FromBody] CreateUserCommand command)
    {
        var response = await _mediator.SendAsync<CreateUserCommand, CreateUserResponse>(command).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListUsersResponse))]
    public async Task<IActionResult> ListUsersAsync([FromQuery] ListUsersRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<ListUsersRequest, ListUsersResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // The caller's own account, read with the user id of the signed-in principal exactly as auth/me reads it.
    [CanonicalRoute("GET", "me")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetCurrentUserResponse))]
    public async Task<IActionResult> GetMeAsync(CancellationToken cancellationToken)
    {
        if (CallerId() is not { } userId) return Unauthorized(new SquidResponse { Code = HttpStatusCode.Unauthorized, Msg = "Invalid token" });

        var response = await _mediator.RequestAsync<GetCurrentUserRequest, GetCurrentUserResponse>(new GetCurrentUserRequest { UserId = userId }, cancellationToken).ConfigureAwait(false);

        if (response.Data == null) return Unauthorized(new SquidResponse { Code = HttpStatusCode.Unauthorized, Msg = "User not found" });

        return Ok(response);
    }

    [CanonicalRoute("GET", "me/permissions")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMyPermissionsResponse))]
    public async Task<IActionResult> GetMyPermissionsAsync(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetMyPermissionsRequest, GetMyPermissionsResponse>(new GetMyPermissionsRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    // The caller's own password: whatever user id the body names is replaced by the signed-in principal's.
    [CanonicalRoute("POST", "me/password")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ChangePasswordResponse))]
    public Task<IActionResult> ChangeMyPasswordAsync([FromBody] ChangePasswordCommand command, CancellationToken cancellationToken)
    {
        if (CallerId() is not { } userId) return Task.FromResult<IActionResult>(Unauthorized(new SquidResponse { Code = HttpStatusCode.Unauthorized, Msg = "Invalid token" }));

        command.UserId = userId;

        return ChangeUserPasswordAsync(command, cancellationToken);
    }

    // Another user's password needs UserEdit; the caller's own needs the current password. Both rules live in the command's handler.
    [CanonicalRoute("POST", "{userId:int}/password")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ChangePasswordResponse))]
    public async Task<IActionResult> ChangeUserPasswordAsync([FromBody] ChangePasswordCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ChangePasswordCommand, ChangePasswordResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("PUT", "{userId:int}/status")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateUserStatusResponse))]
    public async Task<IActionResult> UpdateUserStatusAsync([FromBody] UpdateUserStatusCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<UpdateUserStatusCommand, UpdateUserStatusResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "me/mfa")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetMyMfaStatusResponse))]
    public async Task<IActionResult> GetMyMfaStatusAsync(CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<GetMyMfaStatusRequest, GetMyMfaStatusResponse>(new GetMyMfaStatusRequest(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "me/mfa/enrollment/start")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(StartSelfMfaEnrollmentResponse))]
    public async Task<IActionResult> StartSelfMfaEnrollmentAsync([FromBody] StartSelfMfaEnrollmentCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<StartSelfMfaEnrollmentCommand, StartSelfMfaEnrollmentResponse>(command ?? new StartSelfMfaEnrollmentCommand(), cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "me/mfa/enrollment/confirm")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ConfirmSelfMfaEnrollmentResponse))]
    public async Task<IActionResult> ConfirmSelfMfaEnrollmentAsync([FromBody] ConfirmSelfMfaEnrollmentCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ConfirmSelfMfaEnrollmentCommand, ConfirmSelfMfaEnrollmentResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "me/mfa/disable")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DisableSelfMfaResponse))]
    public async Task<IActionResult> DisableSelfMfaAsync([FromBody] DisableSelfMfaCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<DisableSelfMfaCommand, DisableSelfMfaResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "me/mfa/recovery-codes/rotate")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RotateMfaRecoveryCodesResponse))]
    public async Task<IActionResult> RotateMfaRecoveryCodesAsync([FromBody] RotateMfaRecoveryCodesCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<RotateMfaRecoveryCodesCommand, RotateMfaRecoveryCodesResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{userId:int}/mfa/reset")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ResetUserMfaResponse))]
    public async Task<IActionResult> ResetUserMfaAsync([FromBody] ResetUserMfaCommand command, CancellationToken cancellationToken)
    {
        var response = await _mediator.SendAsync<ResetUserMfaCommand, ResetUserMfaResponse>(command, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    private int? CallerId() => int.TryParse(User.Claims.FirstOrDefault(x => x.Type == ClaimTypes.NameIdentifier)?.Value, out var userId) ? userId : null;
}
