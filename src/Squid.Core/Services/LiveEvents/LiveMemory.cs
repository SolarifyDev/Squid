using System.Buffers;
using System.Text.Json;
using Squid.Message.Models.LiveEvents;

namespace Squid.Core.Services.LiveEvents;

/// <summary>
/// What a server remembers of one followed piece of work: its state and items as last read and the last of its lines, each as the JSON it is sent as. It turns a reading into what changed since the reading before, and gives
/// a reader who joins a snapshot without a database read. Not thread-safe: its feed guards it.
/// </summary>
internal sealed class LiveMemory(int lineLimit)
{
    // As the API writes its answers, so a line reads the same in a stream as in a page of the log.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HashSet<long> _lineIds = [];
    private List<StoredLine> _lines = [];
    private List<StoredItem> _items = [];
    private byte[] _state;
    private bool _hasWholeLog = true;

    /// <summary>The number of the last line read; null when there is none.</summary>
    public long? Position => _lines.Count == 0 ? null : _lines[^1].Sequence;

    /// <summary>Whether there are lines after <paramref name="after"/> that are not remembered any more.</summary>
    public bool HasForgottenLinesAfter(long after) => !_hasWholeLog && after < _lines[0].Sequence - 1;

    /// <summary>What <paramref name="reading"/> changes; null when it changes nothing. The end of the work is always told, with its state.</summary>
    public LiveEvent Apply(LiveReading reading)
    {
        var state = Serialize(reading.State);
        var items = reading.Items.Select(item => new StoredItem(item.Part, item.Id, Serialize(item.Value))).ToList();
        var lines = reading.Lines.Where(IsNew).Select(line => new StoredLine(line.Sequence, line.Id, Serialize(line.Value))).ToList();

        var newState = reading.Finished || !Same(_state, state) ? state : null;
        var newItems = NewItems(items);

        _state = state;
        _items = items;
        Remember(lines);

        if (newState == null && newItems.Count == 0 && lines.Count == 0) return null;

        return Event(reading.Finished ? LiveEventNames.Finished : LiveEventNames.Change, null, newState, newItems, lines);
    }

    /// <summary>
    /// Everything, with the lines after <paramref name="after"/> when they are all remembered and no more than <paramref name="tail"/>; otherwise with the last <paramref name="tail"/> lines, for a reader that starts over.
    /// </summary>
    public LiveEvent Snapshot(long? after, int? tail)
    {
        var following = after is { } cursor && CanContinueFrom(cursor) ? _lines.Where(line => line.Sequence > cursor).ToList() : null;
        var resumed = following != null && (tail == null || following.Count <= tail);

        return Event(LiveEventNames.Snapshot, resumed, _state, _items, resumed ? following : _lines.TakeLast(tail ?? lineLimit).ToList());
    }

    /// <summary>Everything but the lines, for a reader whose next lines are not remembered and follow by the page.</summary>
    public LiveEvent SnapshotWithoutLines(long after) => Event(LiveEventNames.Snapshot, true, _state, _items, []) with { Cursor = after };

    /// <summary>The end of the work, for a reader who joins after it.</summary>
    public LiveEvent End() => Event(LiveEventNames.Finished, null, _state, [], []);

    /// <summary>A page of older lines as an event; the memory is not touched.</summary>
    public static LiveEvent Page(IReadOnlyList<LiveLine> lines)
    {
        var stored = lines.Select(line => new StoredLine(line.Sequence, line.Id, Serialize(line.Value))).ToList();

        return new LiveEvent(LiveEventNames.Change, stored[^1].Sequence, Write(null, null, [], stored));
    }

    // A number this work has not reached is no cursor of it.
    private bool CanContinueFrom(long after) => after <= (Position ?? 0) && !HasForgottenLinesAfter(after);

    // Lines come in number order. One stored late, with a lower number than a line already read (a server that was frozen while another took its work over), is only recognised by its id.
    private bool IsNew(LiveLine line) => Position is not { } position || line.Sequence > position || (line.Sequence >= _lines[0].Sequence && !_lineIds.Contains(line.Id));

    private List<StoredItem> NewItems(List<StoredItem> items)
    {
        var known = _items.ToDictionary(item => (item.Part, item.Id), item => item.Json);

        return items.Where(item => !known.TryGetValue((item.Part, item.Id), out var json) || !Same(json, item.Json)).ToList();
    }

    private void Remember(List<StoredLine> lines)
    {
        if (lines.Count == 0) return;

        var inOrder = Position is not { } position || lines[0].Sequence > position;

        _lines.AddRange(lines);

        if (!inOrder) _lines = _lines.OrderBy(line => line.Sequence).ThenBy(line => line.Id).ToList();

        // As many as are remembered may be all there are, or only the last of them.
        if (_lines.Count >= lineLimit) _hasWholeLog = false;
        if (_lines.Count > lineLimit) _lines.RemoveRange(0, _lines.Count - lineLimit);

        _lineIds.Clear();
        _lineIds.UnionWith(_lines.Select(line => line.Id));
    }

    private LiveEvent Event(string name, bool? resumed, byte[] state, IReadOnlyList<StoredItem> items, IReadOnlyList<StoredLine> lines) => new(name, Position, Write(resumed, state, items, lines));

    private static ReadOnlyMemory<byte> Write(bool? resumed, byte[] state, IReadOnlyList<StoredItem> items, IReadOnlyList<StoredLine> lines)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();

            if (resumed != null) json.WriteBoolean("resumed", resumed.Value);

            if (state != null) WriteValue(json, "state", state);

            foreach (var part in items.GroupBy(item => item.Part)) WriteList(json, part.Key, part.Select(item => item.Json));

            if (lines.Count > 0) WriteList(json, "lines", lines.Select(line => line.Json));

            json.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    private static void WriteValue(Utf8JsonWriter json, string name, byte[] value)
    {
        json.WritePropertyName(name);
        json.WriteRawValue(value, skipInputValidation: true);
    }

    private static void WriteList(Utf8JsonWriter json, string name, IEnumerable<byte[]> values)
    {
        json.WriteStartArray(name);

        foreach (var value in values) json.WriteRawValue(value, skipInputValidation: true);

        json.WriteEndArray();
    }

    private static byte[] Serialize(object value) => JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), Json);

    private static bool Same(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);

    private sealed record StoredItem(string Part, long Id, byte[] Json);

    private sealed record StoredLine(long Sequence, long Id, byte[] Json);
}
