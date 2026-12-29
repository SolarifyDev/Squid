using Microsoft.AspNetCore.Authorization;
using Squid.Api.LiveEvents;
using Squid.Api.Routing;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.Api.Controllers;

/// <summary>What an AI says about the failed publish of an app, <c>api/v2/apps/{projectId}/failures/{taskId}/advice</c> (canonical only). A person reads the whole text that would be sent; nothing is sent to a model until they ask.</summary>
[ApiController]
[Authorize]
[Route("api/apps")]
[CanonicalRoutes("2026-12-29")]
public class FailureAdviceController(IMediator mediator, ILiveStreams live) : ControllerBase
{
    /// <summary>The whole text that would be sent, to whom, and what was answered. 404 unless the task is the app's last publish and failed for a reason an AI may be asked about.</summary>
    [CanonicalRoute("GET", "{projectId:int}/failures/{taskId:int}/advice")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetFailureAdviceResponse))]
    public async Task<IActionResult> GetFailureAdviceAsync([FromRoute] int projectId, [FromRoute] int taskId, CancellationToken ct)
    {
        return Ok(await ReadAsync(projectId, taskId, ct).ConfigureAwait(false));
    }

    /// <summary>Asks the model. Refused with 409 when the text (<c>advice_text_changed</c>) or the model is not the one the person was shown any more, when none can be asked, or when it was asked too often.</summary>
    [CanonicalRoute("POST", "{projectId:int}/failures/{taskId:int}/advice")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(RequestFailureAdviceResponse))]
    public async Task<IActionResult> RequestFailureAdviceAsync([FromBody] RequestFailureAdviceCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<RequestFailureAdviceCommand, RequestFailureAdviceResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Stops the open question. Nothing more is sent.</summary>
    [CanonicalRoute("POST", "{projectId:int}/failures/{taskId:int}/advice/cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelFailureAdviceResponse))]
    public async Task<IActionResult> CancelFailureAdviceAsync([FromBody] CancelFailureAdviceCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CancelFailureAdviceCommand, CancelFailureAdviceResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>How far the question asked last is, as server-sent events, until it is over; then the advice is read anew. For whoever may ask; 404 when nobody did.</summary>
    [CanonicalRoute("GET", "{projectId:int}/failures/{taskId:int}/advice/events")]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(PackageAdviceLiveUpdateDto))]
    public async Task GetFailureAdviceEventsAsync([FromRoute] int projectId, [FromRoute] int taskId, [FromQuery] LiveStreamQuery query, CancellationToken ct)
    {
        var now = await ReadAsync(projectId, taskId, ct).ConfigureAwait(false);

        if (now.Data.Id is not { } adviceId)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Asked again and again while the stream is open, so without making the text.
        await live.AnswerAsync(HttpContext, LiveTopic.PackageAdvice(adviceId), query, (sender, token) => sender.RequestAsync<CheckFailureAdviceAccessRequest, CheckFailureAdviceAccessResponse>(new CheckFailureAdviceAccessRequest { ProjectId = projectId, TaskId = taskId }, token)).ConfigureAwait(false);
    }

    private Task<GetFailureAdviceResponse> ReadAsync(int projectId, int taskId, CancellationToken ct) => mediator.RequestAsync<GetFailureAdviceRequest, GetFailureAdviceResponse>(new GetFailureAdviceRequest { ProjectId = projectId, TaskId = taskId }, ct);
}
