namespace Squid.Core.Services.Apps.Setups;

/// <summary>
/// A server's hold on a run while it works on it: renews the lease beside the work, and cancels <see cref="Token"/>, which all of the work runs on, as soon as the run is somebody else's, or could be soon because renewing
/// failed for three quarters of the lease. So a server that lost a run stops before another one begins.
/// </summary>
public sealed class AppSetupHold : IAsyncDisposable
{
    private readonly CancellationTokenSource _work;
    private readonly CancellationTokenSource _over = new();
    private readonly Task _renewing;

    public AppSetupHold(Func<CancellationToken, Task<bool>> renew, TimeSpan lease, TimeSpan every, CancellationToken ct)
    {
        _work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _renewing = KeepAsync(renew, lease * 0.75, every);
    }

    public CancellationToken Token => _work.Token;

    /// <summary>Whether the run is, or may soon be, another server's. Nothing may be written for it any more.</summary>
    public bool IsLost { get; private set; }

    private async Task KeepAsync(Func<CancellationToken, Task<bool>> renew, TimeSpan safeFor, TimeSpan every)
    {
        var safeUntil = DateTime.UtcNow + safeFor;

        while (!_over.IsCancellationRequested)
        {
            await DelayAsync(Shorter(every, safeUntil - DateTime.UtcNow)).ConfigureAwait(false);

            if (_over.IsCancellationRequested) return;

            var askedAt = DateTime.UtcNow;
            var isHeld = await TryRenewAsync(renew, safeUntil - askedAt).ConfigureAwait(false);

            if (isHeld == true) safeUntil = askedAt + safeFor;

            if (isHeld == false || DateTime.UtcNow >= safeUntil)
            {
                await LoseAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    // Null: nobody could say.
    private async Task<bool?> TryRenewAsync(Func<CancellationToken, Task<bool>> renew, TimeSpan within)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_over.Token);

        limit.CancelAfter(Shorter(TimeSpan.MaxValue, within));

        try
        {
            return await renew(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_over.IsCancellationRequested) Log.Warning(ex, "App setup: the lease of a run could not be renewed");

            return null;
        }
    }

    private async Task LoseAsync()
    {
        if (_over.IsCancellationRequested) return;

        IsLost = true;

        await _work.CancelAsync().ConfigureAwait(false);
    }

    private async Task DelayAsync(TimeSpan time)
    {
        try
        {
            await Task.Delay(time, _over.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static TimeSpan Shorter(TimeSpan limit, TimeSpan time) => time < TimeSpan.Zero ? TimeSpan.Zero : time < limit ? time : limit;

    public async ValueTask DisposeAsync()
    {
        await _over.CancelAsync().ConfigureAwait(false);
        await _renewing.ConfigureAwait(false);

        _work.Dispose();
        _over.Dispose();
    }
}
