using System.Threading.Channels;

namespace Squid.Core.Services.LiveEvents;

/// <summary>For whoever writes: says that a piece of long work changed, once the change is in the database.</summary>
public interface ILiveSignal
{
    /// <summary>Returns at once and never throws: telling readers must not slow or fail the work itself.</summary>
    void Changed(LiveTopic topic);
}

/// <summary>For whoever waits for a piece of long work to change, instead of reading it again and again.</summary>
public interface ILiveWatcher
{
    /// <summary>Hears every change from now on, until disposed. Open it before reading, so that no change falls between the two.</summary>
    ILiveWatch Watch(LiveTopic topic);
}

public interface ILiveWatch : IDisposable
{
    /// <summary>Waits up to <paramref name="timeout"/>; true when a change ended the wait. Changes while nobody waits are kept for the next wait, as one. Cancelling <paramref name="ct"/> throws <see cref="OperationCanceledException"/>.</summary>
    Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct);

    /// <summary>Ends this one's current or next wait, as a change would.</summary>
    void Wake();
}

public sealed class LiveSignal(ILiveRelay relay) : ILiveSignal, ILiveWatcher, ISingletonDependency
{
    private readonly object _gate = new();
    private readonly Dictionary<LiveTopic, List<LiveWatch>> _watches = [];
    private bool _listening;

    /// <summary>What somebody on this server waits for.</summary>
    internal IReadOnlyCollection<LiveTopic> Watched
    {
        get { lock (_gate) return _watches.Keys.ToList(); }
    }

    public void Changed(LiveTopic topic)
    {
        Wake(topic);

        try
        {
            relay.Send(topic);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Live events: the other servers were not told that {Topic} changed; they read it again on their own", topic);
        }
    }

    public ILiveWatch Watch(LiveTopic topic)
    {
        var watch = new LiveWatch(ended => Forget(topic, ended));

        lock (_gate)
        {
            if (!_watches.TryGetValue(topic, out var others)) _watches[topic] = others = [];

            others.Add(watch);

            if (_listening) return watch;

            _listening = true;
        }

        relay.Listen(Wake);

        return watch;
    }

    private void Wake(LiveTopic topic)
    {
        lock (_gate)
        {
            if (!_watches.TryGetValue(topic, out var watches)) return;

            foreach (var watch in watches) watch.Wake();
        }
    }

    private void Forget(LiveTopic topic, LiveWatch ended)
    {
        lock (_gate)
        {
            if (!_watches.TryGetValue(topic, out var watches) || !watches.Remove(ended)) return;

            if (watches.Count == 0) _watches.Remove(topic);
        }
    }

    private sealed class LiveWatch(Action<LiveWatch> ended) : ILiveWatch
    {
        private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        public void Wake() => _changes.Writer.TryWrite(0);

        public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);

            limit.CancelAfter(timeout);

            try
            {
                await _changes.Reader.ReadAsync(limit.Token).ConfigureAwait(false);

                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }

        public void Dispose() => ended(this);
    }
}
