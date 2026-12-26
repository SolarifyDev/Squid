using System.Diagnostics;
using System.Text.Json.Nodes;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Models.LiveEvents;

namespace Squid.IntegrationTests.Helpers;

/// <summary>One event as a client receives it.</summary>
public sealed record LiveFrame(string Name, long? Cursor, JsonObject Data);

/// <summary>
/// A client of a live stream as the contract asks for one, over the hub or over HTTP: it merges every event into what it holds. It fails when a line comes twice or below one it was sent before, so every test that uses it
/// also proves that nothing is doubled or out of order.
/// </summary>
public sealed class LiveReader
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SortedDictionary<long, JsonObject>> _items = [];
    private readonly List<JsonObject> _lines = [];
    private readonly HashSet<long> _lineIds = [];
    private readonly List<LiveFrame> _frames = [];
    private JsonObject _state;

    private LiveReader()
    {
    }

    /// <summary>Over once the stream has ended; faulted when the stream broke or broke the contract.</summary>
    public Task Done { get; private set; }

    public IReadOnlyList<LiveFrame> Frames => Read(() => _frames.ToList());

    public IReadOnlyList<string> Events => Read(() => _frames.Select(f => f.Name).ToList());

    public string State => Read(() => _state?["state"]?.GetValue<string>());

    public JsonObject Task => Read(() => _state);

    public long? Cursor => Read(() => _frames.LastOrDefault(f => f.Cursor != null)?.Cursor);

    public IReadOnlyList<JsonObject> Lines => Read(() => _lines.ToList());

    public IReadOnlyList<long> Sequences => Read(() => _lines.Select(l => l["sequenceNumber"]!.GetValue<long>()).ToList());

    public IReadOnlyList<string> Messages => Read(() => _lines.Select(l => l["messageText"]!.GetValue<string>()).ToList());

    public IReadOnlyList<JsonObject> Items(string part) => Read(() => _items.TryGetValue(part, out var items) ? items.Values.ToList() : []);

    public static LiveReader Of(IAsyncEnumerable<LiveEvent> events) => Of(FramesOf(events));

    public static LiveReader Of(IAsyncEnumerable<LiveFrame> frames)
    {
        var reader = new LiveReader();

        reader.Done = System.Threading.Tasks.Task.Run(async () =>
        {
            await foreach (var frame in frames.ConfigureAwait(false)) reader.Merge(frame);
        });

        return reader;
    }

    /// <summary>Waits until <paramref name="seen"/> holds; fails with what the reader does hold when it does not within <paramref name="within"/> (five seconds unless said).</summary>
    public async Task UntilAsync(Func<LiveReader, bool> seen, string what, TimeSpan? within = null)
    {
        var limit = within ?? TimeSpan.FromSeconds(5);
        var clock = Stopwatch.StartNew();

        while (!seen(this))
        {
            if (Done.IsFaulted) await Done.ConfigureAwait(false);

            if (clock.Elapsed > limit)
                throw new TimeoutException($"The reader did not see {what} within {limit.TotalSeconds:0.#} s. It holds: state {State}, cursor {Cursor}, {Lines.Count} lines (last: {string.Join(" / ", Messages.TakeLast(3))}), steps {string.Join(", ", Items("steps").Select(s => $"{s["name"]}={s["status"]}"))}, events {string.Join(",", Events.TakeLast(12))}");

            await System.Threading.Tasks.Task.Delay(5).ConfigureAwait(false);
        }
    }

    public Task UntilDoneAsync(TimeSpan? within = null) => Done.WaitAsync(within ?? TimeSpan.FromSeconds(10));

    private void Merge(LiveFrame frame)
    {
        lock (_gate)
        {
            if (frame.Name == LiveEventNames.Snapshot && !frame.Data["resumed"]!.GetValue<bool>()) StartOver();

            _frames.Add(frame);

            foreach (var (part, value) in frame.Data) Merge(part, value);
        }
    }

    private void Merge(string part, JsonNode value)
    {
        if (part == "state") _state = value!.AsObject();
        if (value is not JsonArray list) return;

        foreach (var item in list.Select(node => node!.AsObject()))
        {
            if (part == "lines") AddLine(item);
            else ItemsOf(part)[item["id"]!.GetValue<long>()] = item;
        }
    }

    private void AddLine(JsonObject line)
    {
        var sequence = line["sequenceNumber"]!.GetValue<long>();
        var last = _lines.Count == 0 ? 0 : _lines[^1]["sequenceNumber"]!.GetValue<long>();

        if (!_lineIds.Add(line["id"]!.GetValue<long>())) throw new InvalidOperationException($"Line {sequence} came twice");
        if (sequence < last) throw new InvalidOperationException($"Line {sequence} came after line {last}");

        _lines.Add(line);
    }

    private SortedDictionary<long, JsonObject> ItemsOf(string part)
    {
        if (!_items.TryGetValue(part, out var items)) _items[part] = items = [];

        return items;
    }

    private void StartOver()
    {
        _items.Clear();
        _lines.Clear();
        _lineIds.Clear();
    }

    private T Read<T>(Func<T> read)
    {
        lock (_gate) return read();
    }

    private static async IAsyncEnumerable<LiveFrame> FramesOf(IAsyncEnumerable<LiveEvent> events)
    {
        await foreach (var ev in events.ConfigureAwait(false)) yield return new LiveFrame(ev.Name, ev.Cursor, JsonNode.Parse(ev.Data.Span)!.AsObject());
    }
}
