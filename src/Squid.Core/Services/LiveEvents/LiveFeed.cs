using System.Diagnostics;
using Squid.Core.Settings.LiveEvents;

namespace Squid.Core.Services.LiveEvents;

/// <summary>Reads a followed piece of work: at most a page of its lines after <paramref name="after"/>, or its last ones without it. Null when there is no such work.</summary>
internal delegate Task<LiveReading> LiveRead(long? after, CancellationToken ct);

/// <summary>
/// One followed piece of work on this server. A single loop reads it when it changed, or when nobody said so for a while, and tells everyone who follows it what is new, so the database is read once per change and not once per
/// reader.
/// </summary>
internal sealed class LiveFeed
{
    private readonly LiveTopic _topic;
    private readonly LiveRead _read;
    private readonly ILiveWatch _watch;
    private readonly LiveEventSetting _setting;
    private readonly LiveMemory _memory;
    private readonly CancellationTokenSource _stop = new();

    private readonly object _gate = new();
    private readonly List<LiveViewer> _viewers = [];
    private TaskCompletionSource _nextReading = NewReading();
    private int _begunReadings;
    private int _doneReadings;
    private bool _isGone;
    private bool _isOver;

    public LiveFeed(LiveTopic topic, LiveRead read, ILiveWatcher watcher, LiveEventSetting setting)
    {
        _topic = topic;
        _read = read;
        _watch = watcher.Watch(topic);
        _setting = setting;
        _memory = new LiveMemory(setting.LineLimit);
    }

    /// <summary>How many follow this work on this server; its hub counts them.</summary>
    public int Followers { get; set; }

    public void Start()
    {
        // The request of whoever opens the work first (its sign-in, its HttpContext) must not flow into a loop that serves everyone and outlives it.
        using (ExecutionContext.SuppressFlow()) _ = Task.Run(RunAsync);
    }

    public void Stop() => _stop.Cancel();

    /// <summary>
    /// Waits until a reader with this cursor can be answered: until the work has been read, and read once more when the reader is ahead of this server (it comes from another one, which had read further). False when there is no
    /// such work.
    /// </summary>
    public async Task<bool> IsReadyForAsync(long? after, CancellationToken ct)
    {
        var needed = ReadingNeededFor(after);

        while (true)
        {
            Task next;

            lock (_gate)
            {
                if (_isGone) return false;
                if (_isOver || _doneReadings >= needed) return true;

                next = _nextReading.Task;
            }

            await next.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public bool HasForgottenLinesAfter(long after)
    {
        lock (_gate) return _memory.HasForgottenLinesAfter(after);
    }

    public LiveEvent SnapshotWithoutLines(long after)
    {
        lock (_gate) return _memory.SnapshotWithoutLines(after);
    }

    /// <summary>Gives a reader its snapshot and then every change, with none lost between the two.</summary>
    public LiveViewer Attach(long? after, int? tail)
    {
        var viewer = new LiveViewer(_setting.QueueLimit);

        lock (_gate)
        {
            viewer.Offer(_memory.Snapshot(after, tail));

            if (_isOver) viewer.Offer(_memory.End());

            if (_isOver || _isGone) viewer.End();
            else _viewers.Add(viewer);
        }

        return viewer;
    }

    public void Detach(LiveViewer viewer)
    {
        lock (_gate) _viewers.Remove(viewer);
    }

    private int ReadingNeededFor(long? after)
    {
        lock (_gate)
        {
            if (_doneReadings == 0 || after == null || after <= (_memory.Position ?? 0)) return 1;

            _watch.Wake();

            return _begunReadings + 1;
        }
    }

    private async Task RunAsync()
    {
        using var watch = _watch;

        try
        {
            while (!_isOver && !_isGone)
            {
                var began = Stopwatch.GetTimestamp();

                if (!await TryReadAsync(_stop.Token).ConfigureAwait(false)) await WaitForChangeAsync(began, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
    }

    // A failed read changes nothing for anyone: the next one starts where this one did.
    private async Task<bool> TryReadAsync(CancellationToken ct)
    {
        try
        {
            return await ReadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Live events: {Topic} could not be read and is tried again", _topic);

            return false;
        }
    }

    /// <returns>Whether to read on at once: a full page may not be the last.</returns>
    private async Task<bool> ReadAsync(CancellationToken ct)
    {
        var (number, after) = BeginReading();

        var reading = await _read(after, ct).ConfigureAwait(false);
        var isFullPage = after != null && reading?.Lines.Count >= _setting.LineLimit;

        if (isFullPage) reading = reading with { Finished = false };

        // At its end the last lines are read once more: a line stored late, with a number below those already read, is only found this way.
        else if (after != null && reading is { Finished: true }) reading = await _read(null, ct).ConfigureAwait(false);

        Tell(reading, number);

        return isFullPage || _isOver || _isGone;
    }

    private (int Number, long? After) BeginReading()
    {
        lock (_gate) return (++_begunReadings, _doneReadings == 0 ? null : _memory.Position ?? 0);
    }

    private void Tell(LiveReading reading, int number)
    {
        TaskCompletionSource read;

        lock (_gate)
        {
            _isGone = reading == null;
            _isOver = reading is { Finished: true };

            if (reading != null && _memory.Apply(reading) is { } change) _viewers.ForEach(viewer => viewer.Offer(change));

            if (_isGone || _isOver) _viewers.ForEach(viewer => viewer.End());

            _doneReadings = number;
            (read, _nextReading) = (_nextReading, NewReading());
        }

        read.SetResult();
    }

    // Changes that come in a burst are read together: the next read waits until the last one is the shortest gap ago.
    private async Task WaitForChangeAsync(long lastRead, CancellationToken ct)
    {
        await _watch.WaitAsync(_setting.FallbackRead, ct).ConfigureAwait(false);

        var rest = _setting.MinReadGap - Stopwatch.GetElapsedTime(lastRead);

        if (rest > TimeSpan.Zero) await Task.Delay(rest, ct).ConfigureAwait(false);
    }

    private static TaskCompletionSource NewReading() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
