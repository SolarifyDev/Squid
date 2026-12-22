using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Squid.Api.LiveEvents;
using Squid.Api.Routing;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests.Assistant;

namespace Squid.Api.Controllers;

/// <summary>
/// The in-product assistant's conversations, <c>api/v2/assistant-conversations</c> (canonical only): a person's own conversations, the messages they send, the runs that answer them and the
/// stream of a run's events. Starting, sending and cancelling need a person signed in interactively; a conversation that is not the caller's is answered 404.
/// </summary>
[ApiController]
[Authorize]
[Route("api/assistant-conversations")]
[CanonicalRoutes("2026-12-16")]
public class AssistantConversationController(IMediator mediator, IAssistantEventStream events, IHostApplicationLifetime lifetime) : ControllerBase
{
    private static readonly JsonSerializerOptions EventJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    [CanonicalRoute("POST", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CreateAssistantConversationResponse))]
    public async Task<IActionResult> CreateAssistantConversationAsync([FromBody] CreateAssistantConversationCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CreateAssistantConversationCommand, CreateAssistantConversationResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListAssistantConversationsResponse))]
    public async Task<IActionResult> ListAssistantConversationsAsync([FromQuery] ListAssistantConversationsRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<ListAssistantConversationsRequest, ListAssistantConversationsResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Whether the assistant is switched on and its connection tested: any signed-in person may ask, so a client can hide its button. The literal segment wins over <c>{conversationId}</c>.</summary>
    [CanonicalRoute("GET", "availability")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAssistantAvailabilityResponse))]
    public async Task<IActionResult> GetAssistantAvailabilityAsync([FromQuery] GetAssistantAvailabilityRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAssistantAvailabilityRequest, GetAssistantAvailabilityResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{conversationId}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAssistantConversationResponse))]
    public async Task<IActionResult> GetAssistantConversationAsync([FromQuery] GetAssistantConversationRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAssistantConversationRequest, GetAssistantConversationResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Adds the message and queues the run that answers it; 409 while a run is active in the conversation.</summary>
    [CanonicalRoute("POST", "{conversationId}/messages")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(SendAssistantMessageResponse))]
    public async Task<IActionResult> SendAssistantMessageAsync([FromBody] SendAssistantMessageCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<SendAssistantMessageCommand, SendAssistantMessageResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>Removes the conversation with its messages, runs and events; 409 <c>AssistantRunActive</c> while a run is active in it, 404 when it is not the caller's.</summary>
    [CanonicalRoute("DELETE", "{conversationId}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DeleteAssistantConversationResponse))]
    public async Task<IActionResult> DeleteAssistantConversationAsync([FromQuery] DeleteAssistantConversationCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<DeleteAssistantConversationCommand, DeleteAssistantConversationResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "{conversationId}/runs/{runId}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetAssistantRunResponse))]
    public async Task<IActionResult> GetAssistantRunAsync([FromQuery] GetAssistantRunRequest request, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetAssistantRunRequest, GetAssistantRunResponse>(request, ct).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("POST", "{conversationId}/runs/{runId}/cancel")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelAssistantRunResponse))]
    public async Task<IActionResult> CancelAssistantRunAsync([FromBody] CancelAssistantRunCommand command, CancellationToken ct)
    {
        var response = await mediator.SendAsync<CancelAssistantRunCommand, CancelAssistantRunResponse>(command, ct).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// The run's events as server-sent events, from the first after <paramref name="after"/> (the <c>id</c> of the last event a client saw), until the run's final event or the client leaves. Read
    /// from the table, so any replica serves it. The run is looked up first, so a run that is not the caller's answers a plain 404 before the stream starts. When the server is stopping the stream ends (the client reconnects, to
    /// another replica): the host waits for open responses before it stops the background workers, so a stream left open would hold every run of this replica back from being handed over.
    /// </summary>
    [CanonicalRoute("GET", "{conversationId}/runs/{runId}/events")]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(AssistantEventDto))]
    public async Task GetAssistantRunEventsAsync([FromRoute] Guid conversationId, [FromRoute] Guid runId, [FromQuery] long after, CancellationToken ct)
    {
        await mediator.RequestAsync<GetAssistantRunRequest, GetAssistantRunResponse>(new GetAssistantRunRequest { ConversationId = conversationId, RunId = runId }, ct).ConfigureAwait(false);

        using var untilStopping = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);

        try
        {
            await ServerSentEvents.WriteAsync(Response, EventsOf(events.StreamAsync(conversationId, runId, after, untilStopping.Token)), KeepAliveInterval, untilStopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The client left: the stream ends quietly.
        }
    }

    private static async IAsyncEnumerable<LiveEvent> EventsOf(IAsyncEnumerable<AssistantEventDto> stream)
    {
        await foreach (var ev in stream.ConfigureAwait(false))
        {
            var data = new JsonObject { ["seq"] = ev.Seq, ["kind"] = ev.Kind, ["payload"] = JsonNode.Parse(ev.PayloadJson), ["createdDate"] = ev.CreatedDate };

            yield return new LiveEvent(ev.Kind, ev.Seq, JsonSerializer.SerializeToUtf8Bytes(data, EventJson));
        }
    }
}
