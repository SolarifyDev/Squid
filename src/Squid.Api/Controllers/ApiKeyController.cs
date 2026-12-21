using Squid.Api.Routing;
using Squid.Message.Commands.Account;
using Squid.Message.Contracts;
using Squid.Message.Requests.Account;

namespace Squid.Api.Controllers;

/// <summary>
/// API keys of one user (<c>users/{userId}/api-keys</c>, or <c>users/me/api-keys</c> for the caller) and every key in the system
/// (<c>api-keys</c>). Canonical routes only. Who may act on whose keys is declared on the messages and enforced by the mediator's authorization pipe.
/// </summary>
[ApiController]
[Route("api")]
[CanonicalRoutes("2026-11-29")]
public class ApiKeyController : ControllerBase
{
    private readonly IMediator _mediator;

    public ApiKeyController(IMediator mediator)
    {
        _mediator = mediator;
    }

    // [CanonicalRoute("GET", "users/{userId:int}/api-keys")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListUserApiKeysResponse))]
    // public async Task<IActionResult> ListUserApiKeysAsync([FromQuery] ListUserApiKeysRequest request, CancellationToken cancellationToken)
    // {
    //     var response = await _mediator.RequestAsync<ListUserApiKeysRequest, ListUserApiKeysResponse>(request, cancellationToken).ConfigureAwait(false);
    //
    //     return Ok(response);
    // }
    //
    // [CanonicalRoute("GET", "users/me/api-keys")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListUserApiKeysResponse))]
    // public Task<IActionResult> ListMyApiKeysAsync([FromQuery] ListUserApiKeysRequest request, CancellationToken cancellationToken) => ListUserApiKeysAsync(request.ForCaller(), cancellationToken);
    //
    // [CanonicalRoute("POST", "users/{userId:int}/api-keys")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateUserApiKeyResponse))]
    // public async Task<IActionResult> CreateUserApiKeyAsync([FromBody] CreateUserApiKeyCommand command, CancellationToken cancellationToken)
    // {
    //     var response = await _mediator.SendAsync<CreateUserApiKeyCommand, CreateUserApiKeyResponse>(command, cancellationToken).ConfigureAwait(false);
    //
    //     return Ok(response);
    // }
    //
    // [CanonicalRoute("POST", "users/me/api-keys")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateUserApiKeyResponse))]
    // public Task<IActionResult> CreateMyApiKeyAsync([FromBody] CreateUserApiKeyCommand command, CancellationToken cancellationToken) => CreateUserApiKeyAsync(command.ForCaller(), cancellationToken);
    //
    // [CanonicalRoute("DELETE", "users/{userId:int}/api-keys/{id:int}")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteUserApiKeyResponse))]
    // public async Task<IActionResult> DeleteUserApiKeyAsync([FromQuery] DeleteUserApiKeyCommand command, CancellationToken cancellationToken)
    // {
    //     var response = await _mediator.SendAsync<DeleteUserApiKeyCommand, DeleteUserApiKeyResponse>(command, cancellationToken).ConfigureAwait(false);
    //
    //     return Ok(response);
    // }
    //
    // [CanonicalRoute("DELETE", "users/me/api-keys/{id:int}")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteUserApiKeyResponse))]
    // public Task<IActionResult> DeleteMyApiKeyAsync([FromQuery] DeleteUserApiKeyCommand command, CancellationToken cancellationToken) => DeleteUserApiKeyAsync(command.ForCaller(), cancellationToken);
    //
    // [CanonicalRoute("GET", "api-keys")]
    // [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListApiKeysResponse))]
    // public async Task<IActionResult> ListApiKeysAsync([FromQuery] ListApiKeysRequest request, CancellationToken cancellationToken)
    // {
    //     var response = await _mediator.RequestAsync<ListApiKeysRequest, ListApiKeysResponse>(request, cancellationToken).ConfigureAwait(false);
    //
    //     return Ok(response);
    // }
}
