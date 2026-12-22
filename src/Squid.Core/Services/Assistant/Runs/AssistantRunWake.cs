using System.Threading.Channels;

namespace Squid.Core.Services.Assistant.Runs;

/// <summary>
/// Wakes this replica's run worker when something it may claim has just appeared on this replica (a message was sent, an approval was decided), so a new run does not wait for the idle polling to come round again. Other
/// replicas do not hear of it and keep polling. A signal that comes while the worker is busy is kept for its next wait, and signals that pile up count as one.
/// </summary>
public interface IAssistantRunWake : ISingletonDependency
{
    void Signal();

    /// <summary>Waits up to <paramref name="timeout"/>; true when it ended because of a signal. Cancelling <paramref name="ct"/> throws <see cref="OperationCanceledException"/>.</summary>
    Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct);
}

public sealed class AssistantRunWake : IAssistantRunWake
{
    private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Signal() => _signals.Writer.TryWrite(0);

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);

        limit.CancelAfter(timeout);

        try
        {
            await _signals.Reader.ReadAsync(limit.Token).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
