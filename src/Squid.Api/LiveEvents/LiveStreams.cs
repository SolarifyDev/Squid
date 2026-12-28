using Squid.Api.Errors;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.LiveEvents;

namespace Squid.Api.LiveEvents;

/// <summary>Answers a request with a piece of long work as it happens, as server-sent events (<see cref="LiveEventNames"/>), the same way whatever the work is.</summary>
public interface ILiveStreams
{
    /// <summary>
    /// Writes until the work is done, the client leaves, the client may no longer read the work or this server stops. Who may follow it is who may <paramref name="read"/> it: asked before the first event, when it still answers as any
    /// request does, and again every now and then while the stream is open.
    /// </summary>
    Task AnswerAsync(HttpContext http, LiveTopic topic, LiveStreamQuery query, LiveStreamRead read);

    /// <summary>The same for work that keeps its own numbered events: <paramref name="follow"/> gives them, from where the client left off.</summary>
    Task AnswerAsync(HttpContext http, LiveTopic topic, LiveStreamRead read, Func<CancellationToken, IAsyncEnumerable<LiveEvent>> follow);
}

public sealed class LiveStreams(ILiveHub hub, LiveStreamAccess access, LiveStreamPlaces places, ICurrentUser currentUser, LiveEventSetting setting, IHostApplicationLifetime lifetime) : ILiveStreams
{
    public const int DefaultTail = 200;

    public Task AnswerAsync(HttpContext http, LiveTopic topic, LiveStreamQuery query, LiveStreamRead read) => AnswerAsync(http, topic, read, ct => hub.FollowAsync(topic, query.After, TailOf(query), ct));

    public async Task AnswerAsync(HttpContext http, LiveTopic topic, LiveStreamRead read, Func<CancellationToken, IAsyncEnumerable<LiveEvent>> follow)
    {
        await access.EnsureAsync(http.Request, read, http.RequestAborted).ConfigureAwait(false);

        using var place = places.Take(currentUser.Id ?? 0);
        using var open = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);

        var reason = KeepAskingAsync(http.Request, read, open);
        var isDone = await WriteAsync(http, topic, follow(open.Token)).ConfigureAwait(false);

        await open.CancelAsync().ConfigureAwait(false);

        var ended = LiveEvent.Ended(await reason.ConfigureAwait(false));

        if (!isDone && !http.RequestAborted.IsCancellationRequested) await ServerSentEvents.WriteAsync(http.Response.BodyWriter, ended, http.RequestAborted).ConfigureAwait(false);
    }

    private static int? TailOf(LiveStreamQuery query) => query.Tail ?? (query.After == null ? DefaultTail : null);

    /// <returns>Whether the work itself has nothing more to tell.</returns>
    private async Task<bool> WriteAsync(HttpContext http, LiveTopic topic, IAsyncEnumerable<LiveEvent> events)
    {
        try
        {
            await ServerSentEvents.WriteAsync(http.Response, events, setting.KeepAlive, http.RequestAborted).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Live events: a stream of {Topic} broke off; its reader is asked to open it again", topic);

            return false;
        }
    }

    // Beside the writing, for as long as the stream is open. A question that finds no answer ends the stream as well: nobody reads on because of an old one.
    private async Task<string> KeepAskingAsync(HttpRequest request, LiveStreamRead read, CancellationTokenSource open)
    {
        try
        {
            while (true)
            {
                await Task.Delay(NextQuestion(), open.Token).ConfigureAwait(false);
                await access.EnsureAsync(request, read, open.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            var isRefused = !open.IsCancellationRequested && IsRefusal(ex);

            if (!open.IsCancellationRequested) Log.Information("Live events: a stream closes, its reader {Outcome}: {Reason}", isRefused ? "may no longer read it" : "could not be checked", ex.Message);

            await open.CancelAsync().ConfigureAwait(false);

            return isRefused ? LiveEndReasons.Access : LiveEndReasons.Reconnect;
        }
    }

    // Spread out, so that streams opened together do not all ask at once.
    private TimeSpan NextQuestion() => setting.AccessCheck * (0.75 + Random.Shared.NextDouble() / 2);

    private static bool IsRefusal(Exception exception) => exception is IResourceNotFoundException || (int)SquidErrorResponses.StatusFor(exception) is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound;
}
