using System.Text;
using Squid.Core.Services.Assistant.Models.Exceptions;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>One server-sent event: its <c>event:</c> name (null when none) and its <c>data:</c> lines joined by line breaks.</summary>
public sealed record SseEvent(string Event, string Data);

/// <summary>
/// Reads server-sent events (https://html.spec.whatwg.org/multipage/server-sent-events.html#parsing-an-event-stream): comment lines are ignored, an event ends at a blank line.
/// Memory is bounded while reading, and so is the whole response (<see cref="ModelStreamLimits.MaxResponseBytes"/>, endless small events included): a line longer than <see cref="ModelStreamLimits.MaxSseLineChars"/>, or an event whose data is longer than <see cref="ModelStreamLimits.MaxSseEventChars"/>, fails before more of it is kept.
/// </summary>
public static class SseReader
{
    private const int ReadChunkChars = 8 * 1024;

    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(new TotalLimitedStream(stream), Encoding.UTF8);
        var lines = new BoundedLineReader(reader);

        string eventName = null;
        var data = new StringBuilder();
        var hasData = false;

        while (true)
        {
            var line = await ReadLineAsync(lines, ct).ConfigureAwait(false);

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
        if (data.Length + (long)value.Length + 1 > ModelStreamLimits.MaxSseEventChars)
            throw new ModelResponseInvalidException($"an event of the stream is longer than {ModelStreamLimits.MaxSseEventChars / (1024 * 1024)} MB");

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

    private static async Task<string> ReadLineAsync(BoundedLineReader lines, CancellationToken ct)
    {
        try
        {
            return await lines.ReadLineAsync(ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ModelConnectionLostException($"it broke while the answer was being read ({ex.GetType().Name})");
        }
    }

    /// <summary>Splits text into lines at <c>\n</c>, <c>\r</c> or <c>\r\n</c> like <see cref="StreamReader.ReadLineAsync()"/>, but reads in small chunks and gives up as soon as one line is too long.</summary>
    private sealed class BoundedLineReader(StreamReader reader)
    {
        private readonly char[] _chunk = new char[ReadChunkChars];
        private int _position;
        private int _length;
        private bool _skipLineFeed;

        public async Task<string> ReadLineAsync(CancellationToken ct)
        {
            var line = new StringBuilder();

            while (true)
            {
                if (_position == _length && !await FillAsync(ct).ConfigureAwait(false)) return line.Length > 0 ? line.ToString() : null;

                if (TakeLine(line)) return line.ToString();
            }
        }

        // True once a line break was reached (the line is complete); false when the chunk ended inside the line.
        private bool TakeLine(StringBuilder line)
        {
            if (_skipLineFeed && _position < _length)
            {
                _skipLineFeed = false;

                if (_chunk[_position] == '\n') _position++;
            }

            var start = _position;

            while (_position < _length && _chunk[_position] is not ('\n' or '\r')) _position++;

            Append(line, start, _position - start);

            if (_position == _length) return false;

            _skipLineFeed = _chunk[_position] == '\r';
            _position++;

            return true;
        }

        private void Append(StringBuilder line, int start, int count)
        {
            if (line.Length + (long)count > ModelStreamLimits.MaxSseLineChars)
                throw new ModelResponseInvalidException($"a line of the stream is longer than {ModelStreamLimits.MaxSseLineChars / (1024 * 1024)} MB");

            line.Append(_chunk, start, count);
        }

        private async Task<bool> FillAsync(CancellationToken ct)
        {
            _length = await reader.ReadAsync(_chunk.AsMemory(), ct).ConfigureAwait(false);
            _position = 0;

            return _length > 0;
        }
    }
}
