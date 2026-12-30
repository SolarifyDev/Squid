using System.Diagnostics;

namespace Squid.Core.Services.LiveEvents;

/// <summary>
/// One change wakes everyone who waits for a piece of work, and busy work changes many times a second: one read answers them all, so what the database is asked does not grow with how many wait. There is one read of the same work per
/// <paramref name="gap"/> at most.
/// </summary>
public sealed class SharedReads<TKey, TValue>(Func<TKey, Task<TValue>> read, Func<TimeSpan> gap) where TKey : notnull
{
    private readonly Dictionary<TKey, SharedRead> _next = [];

    /// <summary>The work as read after this call was made, shared with everyone on this server who asks about it.</summary>
    public Task<TValue> ReadAsync(TKey key, CancellationToken ct)
    {
        lock (_next)
        {
            if (!_next.TryGetValue(key, out var next))
            {
                _next[key] = next = new SharedRead();

                // The request of whoever asks first (its sign-in, its HttpContext) must not flow into reads that serve everyone.
                using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => ReadWhileAskedAsync(key, next));
            }

            next.IsAsked = true;

            return next.Answer.Task.WaitAsync(ct);
        }
    }

    private async Task ReadWhileAskedAsync(TKey key, SharedRead current)
    {
        while (BeginNext(key, current) is { } next)
        {
            var clock = Stopwatch.StartNew();

            await AnswerAsync(key, current).ConfigureAwait(false);

            var rest = gap() - clock.Elapsed;

            if (rest > TimeSpan.Zero) await Task.Delay(rest).ConfigureAwait(false);

            current = next;
        }
    }

    // Whoever asks from here on gets the next read: this one may already have passed what they were woken for. Null when nobody asked.
    private SharedRead BeginNext(TKey key, SharedRead current)
    {
        lock (_next)
        {
            if (current.IsAsked) return _next[key] = new SharedRead();

            _next.Remove(key);

            return null;
        }
    }

    private async Task AnswerAsync(TKey key, SharedRead current)
    {
        try
        {
            current.Answer.SetResult(await read(key).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            current.Answer.SetException(ex);

            // Everyone who asked may have left: then nobody else looks at the failure.
            _ = current.Answer.Task.Exception;
        }
    }

    private sealed class SharedRead
    {
        public TaskCompletionSource<TValue> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAsked { get; set; }
    }
}
