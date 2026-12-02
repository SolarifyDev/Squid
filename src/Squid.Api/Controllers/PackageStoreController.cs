using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Requests.PackageStorage;

namespace Squid.Api.Controllers;

/// <summary>
/// Where uploaded packages are stored. Server-wide, so every action requires the <c>AdministerSystem</c> permission, enforced by the
/// <c>[RequiresPermission]</c> attribute on each command and request in the Mediator pipeline.
/// </summary>
[ApiController]
[Authorize]
[Route("api/package-stores")]
[CanonicalRoutes("2026-12-02")]
public class PackageStoreController(IMediator mediator) : ControllerBase
{
    [HttpGet("list")]
    [SucceededBy(nameof(ListPackageStorePageAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListPackageStoresResponse))]
    public async Task<IActionResult> ListPackageStoresAsync([FromQuery] ListPackageStoresRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListPackageStoresRequest, ListPackageStoresResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PackageStoreListResponse))]
    public async Task<IActionResult> ListPackageStorePageAsync([FromQuery] PackageStoreListRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<PackageStoreListRequest, PackageStoreListResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("providers")]
    [SucceededBy(nameof(ListPackageStoreProviderPageAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListPackageStoreProvidersResponse))]
    public async Task<IActionResult> ListPackageStoreProvidersAsync([FromQuery] ListPackageStoreProvidersRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListPackageStoreProvidersRequest, ListPackageStoreProvidersResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "providers")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PackageStoreProviderListResponse))]
    public async Task<IActionResult> ListPackageStoreProviderPageAsync([FromQuery] PackageStoreProviderListRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<PackageStoreProviderListRequest, PackageStoreProviderListResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{id:int}")]
    [CanonicalRoute("GET", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPackageStoreResponse))]
    public async Task<IActionResult> GetPackageStoreAsync([FromRoute] int id, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetPackageStoreRequest, GetPackageStoreResponse>(new GetPackageStoreRequest { Id = id }, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("create")]
    [CanonicalRoute("POST", "", CreatedAt = nameof(GetPackageStoreAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreatePackageStoreResponse))]
    public async Task<IActionResult> CreatePackageStoreAsync([FromBody] CreatePackageStoreCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CreatePackageStoreCommand, CreatePackageStoreResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("update")]
    [CanonicalRoute("PUT", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(UpdatePackageStoreResponse))]
    public async Task<IActionResult> UpdatePackageStoreAsync([FromBody] UpdatePackageStoreCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<UpdatePackageStoreCommand, UpdatePackageStoreResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("delete")]
    [CanonicalRoute("DELETE", "{id:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeletePackageStoreResponse))]
    public async Task<IActionResult> DeletePackageStoreAsync([FromBody] DeletePackageStoreCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeletePackageStoreCommand, DeletePackageStoreResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("set-default")]
    [CanonicalRoute("POST", "{id:int}/default")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SetDefaultPackageStoreResponse))]
    public async Task<IActionResult> SetDefaultPackageStoreAsync([FromBody] SetDefaultPackageStoreCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<SetDefaultPackageStoreCommand, SetDefaultPackageStoreResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("test")]
    [CanonicalRoute("POST", "{id:int}/connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestPackageStoreResponse))]
    public async Task<IActionResult> TestPackageStoreAsync([FromBody] TestPackageStoreCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<TestPackageStoreCommand, TestPackageStoreResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Tests settings that are not saved yet (the "Test" button on a form); writes nothing.</summary>
    [HttpPost("test-settings")]
    [CanonicalRoute("POST", "connection-tests")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(TestPackageStoreSettingsResponse))]
    public async Task<IActionResult> TestPackageStoreSettingsAsync([FromBody] TestPackageStoreSettingsCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<TestPackageStoreSettingsCommand, TestPackageStoreSettingsResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
