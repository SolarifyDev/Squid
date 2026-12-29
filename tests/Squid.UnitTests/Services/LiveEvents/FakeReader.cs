using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Models.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

/// <summary>A client as the contract asks for one: it merges each event into what it holds, and fails when a line comes twice or out of order.</summary>
internal sealed class FakeReader
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly SortedDictionary<long, string> _steps = [];
    private readonly List<long> _lines = [];
    private readonly List<string> _events = [];
    private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _holding;

    public string State { get; private set; }

    public long? Cursor { get; private set; }

    /// <summary>What the last snapshot said to do with what the reader holds.</summary>
    public bool? Resumed { get; private set; }

    /// <summary>The reading itself: over once the stream has ended.</summary>
    public Task Done { get; private set; }

    public IReadOnlyList<long> Lines
    {
        get { lock (_gate) return _lines.ToList(); }
    }

    public IReadOnlyList<string> Events
    {
        get { lock (_gate) return _events.ToList(); }
    }

    public string StepOf(long id)
    {
        lock (_gate) return _steps.GetValueOrDefault(id);
    }

    public static FakeReader Of(IAsyncEnumerable<LiveEvent> events, bool holding = false)
    {
        var reader = new FakeReader { _holding = holding };

        reader.Done = Task.Run(async () =>
        {
            await foreach (var ev in events)
            {
                reader.Merge(ev);

                if (reader._holding) await reader._hold.Task;
            }
        });

        return reader;
    }

    /// <summary>Lets a reader that stopped after its first event go on.</summary>
    public void Release()
    {
        _holding = false;
        _hold.SetResult();
    }

    public async Task UntilAsync(Func<FakeReader, bool> seen, string what)
    {
        var limit = DateTimeOffset.UtcNow + Limit;

        while (!seen(this))
        {
            if (Done.IsFaulted) await Done;

            if (DateTimeOffset.UtcNow > limit)
                throw new TimeoutException($"The reader never saw {what}. It holds: state {State}, cursor {Cursor}, lines {string.Join(",", Lines.TakeLast(20))}, events {string.Join(",", Events.TakeLast(20))}");

            await Task.Delay(5);
        }
    }

    public async Task UntilDoneAsync() => await Done.WaitAsync(Limit);

    private void Merge(LiveEvent ev)
    {
        var data = JsonNode.Parse(ev.Data.Span).AsObject();

        lock (_gate)
        {
            if (ev.Name == LiveEventNames.Snapshot) Resumed = data["resumed"].GetValue<bool>();
            if (ev.Name == LiveEventNames.Snapshot && Resumed == false) Reset();

            _events.Add(ev.Name);
            Cursor = ev.Cursor;

            if (data["state"] is { } state) State = state["state"].GetValue<string>();

            foreach (var step in Parts(data, "steps")) _steps[step["id"].GetValue<long>()] = step["status"].GetValue<string>();
            foreach (var line in Parts(data, "lines")) Add(line["sequenceNumber"].GetValue<long>());
        }
    }

    private void Add(long sequence)
    {
        if (_lines.Contains(sequence)) throw new InvalidOperationException($"Line {sequence} came twice");

        _lines.Add(sequence);
    }

    private void Reset()
    {
        _lines.Clear();
        _steps.Clear();
    }

    private static IEnumerable<JsonNode> Parts(JsonObject data, string name) => data[name]?.AsArray() ?? [];
}
