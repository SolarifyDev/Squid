using Microsoft.AspNetCore.Authorization;
using Squid.Api.Routing;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Api.Controllers;

/// <summary>
/// Package upload tickets by their public id, <c>api/v2/package-upload-tickets</c> (canonical only): a ticket's status and a bounded wait on it,
/// for the person it was issued to (anyone else is answered 404). A namespace of its own, so no package id (not even <c>upload-tickets</c>) can
/// collide with these routes under <c>api/v2/packages</c>. The ticket itself is never part of these URLs.
/// </summary>
[ApiController]
[Authorize]
[Route("api/package-upload-tickets")]
[CanonicalRoutes("2026-12-07")]
public class PackageUploadTicketController(IMediator mediator) : ControllerBase
{
    /// <summary>The ticket's status: pending, uploaded with the stored version, or failed with why.</summary>
    [CanonicalRoute("GET", "{ticketId}", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPackageUploadTicketResponse))]
    public async Task<IActionResult> GetPackageUploadTicketAsync([FromQuery] GetPackageUploadTicketRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetPackageUploadTicketRequest, GetPackageUploadTicketResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    // A bounded long poll (at most 25 seconds): answers once the ticket's file is stored, its upload starts or fails, or it expires.
    [CanonicalRoute("GET", "{ticketId}/progress", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(WaitPackageUploadResponse))]
    public async Task<IActionResult> WaitPackageUploadAsync([FromQuery] WaitPackageUploadRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<WaitPackageUploadRequest, WaitPackageUploadResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }
}
