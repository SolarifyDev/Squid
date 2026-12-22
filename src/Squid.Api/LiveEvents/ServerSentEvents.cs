using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Squid.Core.Services.LiveEvents;

namespace Squid.Api.LiveEvents;

/// <summary>The one way this API answers with server-sent events, whatever they are about.</summary>
public static class ServerSentEvents
{
    public const string ContentType = "text/event-stream";

    /// <summary>
    /// Writes each event as it comes, until there are no more. A silence is filled with comments, so that neither a proxy nor the client takes it for a dead connection. Throws what <paramref name="events"/> throws, and
    /// <see cref="OperationCanceledException"/> once <paramref name="ct"/> says the client left.
    /// </summary>
    public static async Task WriteAsync(HttpResponse response, IAsyncEnumerable<LiveEvent> events, TimeSpan keepAlive, CancellationToken ct)
    {
        await StartAsync(response, ct).ConfigureAwait(false);

        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var timer = new PeriodicTimer(keepAlive);

        await using var reader = events.GetAsyncEnumerator(leaving.Token);

        var silence = timer.WaitForNextTickAsync(CancellationToken.None).AsTask();
        var next = reader.MoveNextAsync().AsTask();

        try
        {
            while (true)
            {
                for (; await Task.WhenAny(next, silence).ConfigureAwait(false) != next; silence = timer.WaitForNextTickAsync(CancellationToken.None).AsTask()) await WriteKeepAliveAsync(response.BodyWriter, ct).ConfigureAwait(false);

                if (!await next.ConfigureAwait(false)) return;

                await WriteAsync(response.BodyWriter, reader.Current, ct).ConfigureAwait(false);

                next = reader.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            // A reader may only be disposed once its step is over.
            await leaving.CancelAsync().ConfigureAwait(false);
            await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public static async Task WriteAsync(PipeWriter body, LiveEvent ev, CancellationToken ct)
    {
        body.Write(Encoding.UTF8.GetBytes(ev.Cursor is { } cursor ? $"id: {cursor}\nevent: {ev.Name}\ndata: " : $"event: {ev.Name}\ndata: "));
        body.Write(ev.Data.Span);
        body.Write("\n\n"u8);

        await body.FlushAsync(ct).ConfigureAwait(false);
    }

    // Sent at once, before there is an event: the client knows its stream is open.
    private static async Task StartAsync(HttpResponse response, CancellationToken ct)
    {
        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        await response.BodyWriter.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteKeepAliveAsync(PipeWriter body, CancellationToken ct)
    {
        body.Write(": keep-alive\n\n"u8);

        await body.FlushAsync(ct).ConfigureAwait(false);
    }
}
