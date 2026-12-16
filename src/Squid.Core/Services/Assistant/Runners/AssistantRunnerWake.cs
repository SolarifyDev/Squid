using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>
/// Wakes a runner's waiting work request the moment something it may take appeared on this replica (a message was sent to its conversation, an approval was settled), so the person does not wait for the next look at the table. Another replica's
/// requests do not hear of it and keep looking every <see cref="AssistantRunnerLimits.WorkPoll"/>. A signal that comes while nobody waits is kept for the next wait, and signals that pile up count as one. Nothing is held for a runner nobody signals.
/// </summary>
public interface IAssistantRunnerWake : ISingletonDependency
{
    void Signal(Guid runnerId);

    /// <summary>Waits up to <paramref name="timeout"/>; true when it ended because of a signal. Cancelling <paramref name="ct"/> throws <see cref="OperationCanceledException"/>.</summary>
    Task<bool> WaitAsync(Guid runnerId, TimeSpan timeout, CancellationToken ct);
}

public sealed class AssistantRunnerWake : IAssistantRunnerWake
{
    private readonly ConcurrentDictionary<Guid, Channel<byte>> _signals = new();

    public void Signal(Guid runnerId) => ChannelOf(runnerId).Writer.TryWrite(0);

    public async Task<bool> WaitAsync(Guid runnerId, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);

        limit.CancelAfter(timeout);

        try
        {
            await ChannelOf(runnerId).Reader.ReadAsync(limit.Token).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private Channel<byte> ChannelOf(Guid runnerId) => _signals.GetOrAdd(runnerId, _ => Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite }));
}
