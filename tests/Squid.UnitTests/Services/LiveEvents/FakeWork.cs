using System.Linq;
using Squid.Core.Services.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

/// <summary>A piece of long work in memory, and the source that reads it. Each read is counted, and can be made to fail or to wait.</summary>
internal sealed class FakeWork : ILiveSource
{
    public const string FakeKind = "fake";
    public static readonly LiveTopic Topic = new(FakeKind, "1");

    private readonly object _gate = new();
    private readonly List<LiveLine> _lines = [];
    private readonly SortedDictionary<long, string> _steps = [];
    private string _state = "Executing";
    private bool _gone;
    private bool _finished;
    private int _failures;
    private int _reads;
    private long _nextId = 1000;

    public string Kind => FakeKind;

    public int Reads => _reads;

    /// <summary>What runs inside a read, before it looks at the work.</summary>
    public Func<Task> DuringRead { get; set; }

    public void Print(int count = 1)
    {
        lock (_gate)
            for (var i = 0; i < count; i++) Store((_lines.LastOrDefault()?.Sequence ?? 0) + 1);
    }

    /// <summary>Stores a line with a number that others were written after.</summary>
    public void PrintLate(long sequence)
    {
        lock (_gate)
        {
            Store(sequence);
            _lines.Sort((left, right) => left.Sequence.CompareTo(right.Sequence));
        }
    }

    public void Forget(long sequence)
    {
        lock (_gate) _lines.RemoveAll(line => line.Sequence == sequence);
    }

    public void Step(long id, string status)
    {
        lock (_gate) _steps[id] = status;
    }

    public void Become(string state, bool finished = false)
    {
        lock (_gate) (_state, _finished) = (state, finished);
    }

    public void Disappear()
    {
        lock (_gate) _gone = true;
    }

    public void FailNextReads(int count)
    {
        lock (_gate) _failures = count;
    }

    public async Task<LiveReading> ReadAsync(string id, long? after, int take, CancellationToken ct)
    {
        Interlocked.Increment(ref _reads);

        if (DuringRead != null) await DuringRead();

        lock (_gate)
        {
            if (_failures > 0)
            {
                _failures--;
                throw new InvalidOperationException("the database does not answer");
            }

            if (_gone) return null;

            var lines = after is { } cursor ? _lines.Where(line => line.Sequence > cursor).Take(take) : _lines.TakeLast(take);
            var steps = _steps.Select(step => new LiveItem("steps", step.Key, new { Id = step.Key, Status = step.Value }));

            return new LiveReading(new { State = _state }, steps.ToList(), lines.ToList(), _finished);
        }
    }

    private void Store(long sequence)
    {
        var id = _nextId++;

        _lines.Add(new LiveLine(sequence, id, new { Id = id, SequenceNumber = sequence }));
    }
}
