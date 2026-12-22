namespace Squid.Core.Services.AiAgents;

/// <summary>Says how a long call is going while it still runs, to whoever made it. The entry point listens when its caller asked to hear it (an MCP client that sent a progress token); nobody else does, and then nothing is told.</summary>
public interface ICallProgress : IScopedDependency
{
    /// <summary>Whether anybody hears it: what is only read to be told need not be read otherwise.</summary>
    bool IsHeard { get; }

    void Listen(Func<string, CancellationToken, Task> hear);

    /// <summary>One short sentence for a person; the same one twice in a row is told once. A listener that fails is let go and never fails the call.</summary>
    Task TellAsync(string message, CancellationToken ct);
}

public sealed class CallProgress : ICallProgress
{
    private Func<string, CancellationToken, Task> _hear;
    private string _last;

    public bool IsHeard => _hear != null;

    public void Listen(Func<string, CancellationToken, Task> hear) => _hear = hear;

    public async Task TellAsync(string message, CancellationToken ct)
    {
        if (_hear == null || message == _last) return;

        _last = message;

        try
        {
            await _hear(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Debug(ex, "The caller no longer hears how its call is going");

            _hear = null;
        }
    }
}
