using System.Diagnostics;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.ScriptExecution;

namespace Squid.Tentacle.Halibut;

/// <summary>
/// Holds status calls until their script has something new. A held call takes up one of the agent's polling connections, so only as many
/// are held as leave <see cref="FreeConnections"/> of them for a cancel, a start or a health check; every other call is answered at once.
/// </summary>
internal sealed class StatusWaits
{
    internal const int FreeConnections = 2;

    /// <summary>The longest a call is held, whatever the server asks for.</summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(50);

    private readonly IScriptNews _news;
    private readonly CancellationToken _closing;
    private int _places;
    private int _held;

    public StatusWaits(IScriptNews news, CancellationToken closing)
    {
        _news = news;
        _closing = closing;
    }

    /// <summary>A polling agent only ever has the connections it opened; with one or two of them no call is held.</summary>
    public void LimitTo(int connections) => _places = Math.Max(0, connections - FreeConnections);

    /// <summary>A listening agent gets a new connection for every call.</summary>
    public void Unlimited() => _places = int.MaxValue;

    /// <summary>True when the caller may ask again at once: there is something new, or the wait is over. False when the call could not be held.</summary>
    public async Task<bool> HoldAsync(ScriptStatusRequestV2 request, CancellationToken ct)
    {
        if (request.WaitMilliseconds <= 0 || _news == null || !_news.CanTellNews(request.Ticket)) return false;

        if (!TryTakePlace()) return false;

        try
        {
            return await WaitForNewsAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _held);
        }
    }

    private async Task<bool> WaitForNewsAsync(ScriptStatusRequestV2 request, CancellationToken ct)
    {
        var limit = LimitFor(request);
        var held = Stopwatch.StartNew();

        while (!_news.HasNews(request.Ticket, request.LastLogSequence) && held.Elapsed < limit)
        {
            if (_closing.IsCancellationRequested) return false;

            await Task.Delay(LookEvery, ct).ConfigureAwait(false);
        }

        return true;
    }

    internal static TimeSpan LimitFor(ScriptStatusRequestV2 request) => TimeSpan.FromMilliseconds(Math.Min(request.WaitMilliseconds, LongestWait.TotalMilliseconds));

    private bool TryTakePlace()
    {
        if (Interlocked.Increment(ref _held) <= _places) return true;

        Interlocked.Decrement(ref _held);

        return false;
    }
}
