using Microsoft.AspNetCore.Authorization;
using Squid.Api.LiveEvents;
using Squid.Api.Routing;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.Api.Controllers;

/// <summary>What an AI suggests for publishing a stored package version, <c>api/v2/packages/{packageId}/versions/{version}/advice</c> (canonical only). Nothing is sent to a model until a person asks.</summary>
[ApiController]
[Authorize]
[Route("api/builtin-feed")]
[CanonicalRoutes("2026-12-28", Resource = "packages")]
public class PackageAdviceController(IMediator mediator, ILiveStreams live) : ControllerBase
{
    /// <summary>What was suggested for this version's file, whether the model can be asked, and where the files would go.</summary>
    [CanonicalRoute("GET", "{packageId}/versions/{version}/advice")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetPackageAdviceResponse))]
    public async Task<IActionResult> GetPackageAdviceAsync([FromQuery] GetPackageAdviceRequest request, CancellationToken ct)
    {
        return Ok(await ReadAsync(mediator, request, ct).ConfigureAwait(false));
    }

    /// <summary>Asks the model. Refused with 409 when it is not the named one any more, cannot be asked, or was asked too often.</summary>
    [CanonicalRoute("POST", "{packageId}/versions/{version}/advice")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RequestPackageAdviceResponse))]
    public async Task<IActionResult> RequestPackageAdviceAsync([FromBody] RequestPackageAdviceCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<RequestPackageAdviceCommand, RequestPackageAdviceResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Stops the open question. Nothing more is sent.</summary>
    [CanonicalRoute("POST", "{packageId}/versions/{version}/advice/cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelPackageAdviceResponse))]
    public async Task<IActionResult> CancelPackageAdviceAsync([FromBody] CancelPackageAdviceCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CancelPackageAdviceCommand, CancelPackageAdviceResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>How far the question asked last is, as server-sent events, until it is over; then the advice is read anew. For whoever may see the package; 404 when nobody asked.</summary>
    [CanonicalRoute("GET", "{packageId}/versions/{version}/advice/events")]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PackageAdviceLiveUpdateDto))]
    public async Task GetPackageAdviceEventsAsync([FromRoute] string packageId, [FromRoute] string version, [FromQuery] LiveStreamQuery query, CancellationToken ct)
    {
        var request = new GetPackageAdviceRequest { PackageId = packageId, Version = version };
        var now = await ReadAsync(mediator, request, ct).ConfigureAwait(false);

        if (now.Data.Id is not { } adviceId)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await live.AnswerAsync(HttpContext, LiveTopic.PackageAdvice(adviceId), query, (sender, token) => ReadAsync(sender, request, token)).ConfigureAwait(false);
    }

    private static Task<GetPackageAdviceResponse> ReadAsync(IMediator sender, GetPackageAdviceRequest request, CancellationToken ct) => sender.RequestAsync<GetPackageAdviceRequest, GetPackageAdviceResponse>(request, ct);
}
