using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.LiveEvents;

namespace Squid.Core.Services.AiAgents;

/// <summary>One call's wait for a long piece of work to end: what to look at, when that is the end, and how it goes in one sentence for a person.</summary>
public sealed record CallWait<T>(LiveTopic Topic, Func<CancellationToken, Task<T>> Look, Func<T, bool> IsOver) where T : class
{
    public required Func<T, string> Describe { get; init; }

    /// <summary>Whether there is work under way. While there is none, no call waits longer than it asked to: nobody may ever start it.</summary>
    public required Func<T, bool> HasBegun { get; init; }

    /// <summary>How long the caller asked to wait.</summary>
    public required TimeSpan Asked { get; init; }

    /// <summary>The longest wait for work under way of a call that runs in the server and has no HTTP time limit.</summary>
    public required TimeSpan InServer { get; init; }
}

/// <summary>Waits for long work in slices, and tells the caller that hears progress (<see cref="ICallProgress"/>) meanwhile how it goes.</summary>
public interface ICallWaiter : IScopedDependency
{
    /// <summary>The last look: the work is over, there is none, or the time is up.</summary>
    Task<T> WaitAsync<T>(CallWait<T> wait, CancellationToken ct) where T : class;
}

public sealed class CallWaiter(ILiveWatcher watcher, LiveEventSetting setting, ICallProgress progress, IRequestProvenanceAccessor provenance, IAssistantRunAccessor assistantRun) : ICallWaiter
{
    public async Task<T> WaitAsync<T>(CallWait<T> wait, CancellationToken ct) where T : class
    {
        using var watch = watcher.Watch(wait.Topic);

        var limit = CallTimeLimit.UntilDone(provenance, assistantRun, wait.InServer, wait.Asked);

        return await new LiveWait<T>(wait.Look, wait.IsOver, seen => wait.HasBegun(seen) ? limit : wait.Asked, setting.FallbackRead) { Meanwhile = (seen, token) => progress.TellAsync(PersonText.Line(wait.Describe(seen)), token) }.RunAsync(watch, ct).ConfigureAwait(false);
    }
}
