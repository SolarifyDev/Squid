using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Squid.Core.Services.LiveEvents;

/// <summary>The events one reader has not taken yet. A reader who lets more than <paramref name="limit"/> bytes pile up is let go: it takes those, and then a new snapshot, so it never holds up the others or fills memory.</summary>
internal sealed class LiveViewer(long limit)
{
    private readonly Channel<LiveEvent> _events = Channel.CreateUnbounded<LiveEvent>(new UnboundedChannelOptions { SingleReader = true });
    private long _waiting;

    public void Offer(LiveEvent ev)
    {
        var before = Interlocked.Add(ref _waiting, ev.Data.Length) - ev.Data.Length;

        // Whatever its size, an event is taken by a reader who has nothing else waiting: a snapshot larger than the limit still arrives.
        if (before > 0 && before + ev.Data.Length > limit) End();
        else _events.Writer.TryWrite(ev);
    }

    /// <summary>Nothing more comes; what waits can still be taken.</summary>
    public void End() => _events.Writer.TryComplete();

    public async IAsyncEnumerable<LiveEvent> TakeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            Interlocked.Add(ref _waiting, -ev.Data.Length);

            yield return ev;
        }
    }
}
