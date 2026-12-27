using Microsoft.AspNetCore.Authorization;
using Squid.Api.LiveEvents;
using Squid.Api.Routing;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Requests.Apps;

namespace Squid.Api.Controllers;

/// <summary>Publishing an app as a run that goes on when the page is closed or Squid restarts, <c>api/v2/apps/setups</c> (canonical only). <c>POST api/v2/apps/publish</c> stays for a caller who wants no run.</summary>
[ApiController]
[Authorize]
[Route("api/apps/setups")]
[CanonicalRoutes("2026-12-27")]
public class AppSetupController(IMediator mediator, ILiveStreams live) : ControllerBase
{
    /// <summary>Starts publishing and answers the run at once. Refused with 409 when the same package is being published already, or too many are.</summary>
    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(StartAppSetupResponse))]
    public async Task<IActionResult> StartAppSetupAsync([FromBody] StartAppSetupCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<StartAppSetupCommand, StartAppSetupResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>The runs the caller may see, newest first: those of the apps they may see, and their own that have no app yet.</summary>
    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListAppSetupsResponse))]
    public async Task<IActionResult> ListAppSetupsAsync([FromQuery] ListAppSetupsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListAppSetupsRequest, ListAppSetupsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>One run: how far it is, or how it ended.</summary>
    [CanonicalRoute("GET", "{setupId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAppSetupResponse))]
    public async Task<IActionResult> GetAppSetupAsync([FromRoute] int setupId, CancellationToken ct)
    {
        return Ok(await ReadAsync(mediator, setupId, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The run as it happens, as server-sent events: first a snapshot, then every change, until it is over. The steps and the log of its deployment are the stream of its task (<c>taskId</c>). An <c>ended</c> event says why a
    /// stream closed before the run was over. For whoever may read the run.
    /// </summary>
    [CanonicalRoute("GET", "{setupId:int}/events")]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(AppSetupLiveUpdateDto))]
    public Task GetAppSetupEventsAsync([FromRoute] int setupId, [FromQuery] LiveStreamQuery query) => live.AnswerAsync(HttpContext, LiveTopic.AppSetup(setupId), query, (sender, ct) => ReadAsync(sender, setupId, ct));

    /// <summary>Cancels a run. Refused with 409 for the moment in which the deployment is being made.</summary>
    [CanonicalRoute("POST", "{setupId:int}/cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelAppSetupResponse))]
    public async Task<IActionResult> CancelAppSetupAsync([FromBody] CancelAppSetupCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CancelAppSetupCommand, CancelAppSetupResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    private static Task<GetAppSetupResponse> ReadAsync(IMediator sender, int setupId, CancellationToken ct) => sender.RequestAsync<GetAppSetupRequest, GetAppSetupResponse>(new GetAppSetupRequest { SetupId = setupId }, ct);
}
