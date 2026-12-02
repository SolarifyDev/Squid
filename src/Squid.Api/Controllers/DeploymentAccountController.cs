using Squid.Api.Routing;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Requests.Deployments.Account;
using Microsoft.AspNetCore.Authorization;

namespace Squid.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/deployment-accounts")]
[CanonicalRoutes("2026-12-01")]
public class DeploymentAccountController : ControllerBase
{
    private readonly IMediator _mediator;

    public DeploymentAccountController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetDeploymentAccountAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateDeploymentAccountResponse))]
    public async Task<IActionResult> CreateDeploymentAccountAsync([FromBody] CreateDeploymentAccountCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<CreateDeploymentAccountCommand, CreateDeploymentAccountResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdateDeploymentAccountResponse))]
    public async Task<IActionResult> UpdateDeploymentAccountAsync([FromBody] UpdateDeploymentAccountCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<UpdateDeploymentAccountCommand, UpdateDeploymentAccountResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteDeploymentAccountsResponse))]
    public async Task<IActionResult> DeleteDeploymentAccountsAsync([FromBody] DeleteDeploymentAccountsCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<DeleteDeploymentAccountsCommand, DeleteDeploymentAccountsResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests unsaved credentials (the create payload).</summary>
    [HttpPost("test")]
    [CanonicalRoute("POST", "connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestUnsavedDeploymentAccountResponse))]
    public async Task<IActionResult> TestDeploymentAccountAsync([FromBody] TestDeploymentAccountCommand command, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TestDeploymentAccountCommand, TestUnsavedDeploymentAccountResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests a saved account, with optional unsaved edits (the update payload) applied first.</summary>
    [HttpPost("{accountId:int}/test")]
    [CanonicalRoute("POST", "{accountId:int}/connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestSavedDeploymentAccountResponse))]
    public async Task<IActionResult> TestSavedDeploymentAccountAsync([FromRoute] int accountId, [FromBody] TestSavedDeploymentAccountCommand command, CancellationToken ct)
    {
        command.AccountId = accountId;   // route value is authoritative over any body value

        var response = await _mediator.SendAsync<TestSavedDeploymentAccountCommand, TestSavedDeploymentAccountResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Runs the connection check of every target that uses the account.</summary>
    [HttpPost("{accountId:int}/test-targets")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestDeploymentAccountTargetsResponse))]
    public async Task<IActionResult> TestDeploymentAccountTargetsAsync([FromRoute] int accountId, CancellationToken ct)
    {
        var response = await _mediator.SendAsync<TestDeploymentAccountTargetsCommand, TestDeploymentAccountTargetsResponse>(new TestDeploymentAccountTargetsCommand { AccountId = accountId }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("list")]
    [SucceededBy(nameof(ListDeploymentAccountsAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentAccountsResponse))]
    public async Task<IActionResult> GetDeploymentAccountsAsync([FromQuery] GetDeploymentAccountsRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetDeploymentAccountsRequest, GetDeploymentAccountsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListDeploymentAccountsResponse))]
    public async Task<IActionResult> ListDeploymentAccountsAsync([FromQuery] ListDeploymentAccountsRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<ListDeploymentAccountsRequest, ListDeploymentAccountsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetDeploymentAccountResponse))]
    public async Task<IActionResult> GetDeploymentAccountAsync([FromQuery] GetDeploymentAccountRequest request, CancellationToken ct)
    {
        var response = await _mediator.RequestAsync<GetDeploymentAccountRequest, GetDeploymentAccountResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
