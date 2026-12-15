using System.Text;
using Squid.Core.Services.Assistant.Models.Exceptions;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>One server-sent event: its <c>event:</c> name (null when none) and its <c>data:</c> lines joined by line breaks.</summary>
public sealed record SseEvent(string Event, string Data);

/// <summary>Reads server-sent events (https://html.spec.whatwg.org/multipage/server-sent-events.html#parsing-an-event-stream): comment lines are ignored, an event ends at a blank line.</summary>
public static class SseReader
{
    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string eventName = null;
        var data = new StringBuilder();
        var hasData = false;

        while (true)
        {
            var line = await ReadLineAsync(reader, ct).ConfigureAwait(false);

            if (line == null) break;

            if (line.Length == 0)
            {
                if (hasData) yield return new SseEvent(eventName, data.ToString());

                eventName = null;
                data.Clear();
                hasData = false;

                continue;
            }

            if (line[0] == ':') continue;

            var (field, value) = SplitField(line);

            if (field == "event") eventName = value;
            else if (field == "data") hasData = AppendData(data, hasData, value);
        }

        if (hasData) yield return new SseEvent(eventName, data.ToString());
    }

    private static bool AppendData(StringBuilder data, bool hasData, string value)
    {
        if (hasData) data.Append('\n');

        data.Append(value);

        return true;
    }

    private static (string Field, string Value) SplitField(string line)
    {
        var colon = line.IndexOf(':');

        if (colon < 0) return (line, string.Empty);

        var value = line[(colon + 1)..];

        return (line[..colon], value.StartsWith(' ') ? value[1..] : value);
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadLineAsync(ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ModelUnreachableException($"the connection broke while reading the answer ({ex.GetType().Name})");
        }
    }
}
