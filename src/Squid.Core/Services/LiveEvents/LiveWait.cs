using System.Diagnostics;

namespace Squid.Core.Services.LiveEvents;

/// <summary>
/// Waits for something in a piece of long work: looks now, and again each time the work changed or nobody said so for <paramref name="Fallback"/>, until a look is enough, there is nothing to look at or the time is up.
/// <paramref name="Limit"/> is the whole wait the last look is worth.
/// Nothing is held open while it sleeps.
/// </summary>
public sealed record LiveWait<T>(Func<CancellationToken, Task<T>> Look, Func<T, bool> IsEnough, Func<T, TimeSpan> Limit, TimeSpan Fallback) where T : class
{
    /// <summary>What to do after a look that was not enough, such as telling the caller how it goes.</summary>
    public Func<T, CancellationToken, Task> Meanwhile { get; init; }

    /// <summary>The last look. Open <paramref name="watch"/> before anything is read, so that no change is missed.</summary>
    public async Task<T> RunAsync(ILiveWatch watch, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();

        while (true)
        {
            var seen = await Look(ct).ConfigureAwait(false);

            if (seen == null || IsEnough(seen)) return seen;

            var limit = Limit(seen);

            if (clock.Elapsed >= limit) return seen;

            if (Meanwhile != null) await Meanwhile(seen, ct).ConfigureAwait(false);

            await watch.WaitAsync(Bounded(limit - clock.Elapsed), ct).ConfigureAwait(false);
        }
    }

    private TimeSpan Bounded(TimeSpan left) => TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(Fallback.TotalMilliseconds, left.TotalMilliseconds)));
}
