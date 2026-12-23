using Autofac;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

internal static class TaskPulseFakes
{
    /// <summary>The production reads that waiting calls share, over mocked data.</summary>
    public static ServerTaskPulses PulsesOver(IServerTaskDataProvider tasks, IServerTaskLogDataProvider logs, IActivityLogDataProvider activities, int gap = 1)
    {
        var builder = new ContainerBuilder();
        builder.RegisterInstance(tasks);
        builder.RegisterInstance(logs);
        builder.RegisterInstance(activities);

        return new ServerTaskPulses(builder.Build(), new ServerTaskProgressWaitSetting { ReadGapMilliseconds = gap });
    }
}

/// <summary>Says when those who wait have gone to sleep, so that a test need not guess how long that takes.</summary>
internal sealed class CountingWatcher(ILiveWatcher watcher) : ILiveWatcher
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private int _sleeps;

    public ILiveWatch Watch(LiveTopic topic) => new Counted(this, watcher.Watch(topic));

    /// <summary>Until somebody has gone to sleep this many times in all.</summary>
    public async Task SleptAsync(int times)
    {
        var left = new CancellationTokenSource(Limit);

        while (Volatile.Read(ref _sleeps) < times)
        {
            if (left.IsCancellationRequested) throw new TimeoutException($"only {_sleeps} of {times} sleeps within {Limit.TotalSeconds} s: a wait ended early, or never got that far");

            await Task.Delay(5);
        }
    }

    private sealed class Counted(CountingWatcher counter, ILiveWatch watch) : ILiveWatch
    {
        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            Interlocked.Increment(ref counter._sleeps);

            return watch.WaitAsync(timeout, ct);
        }

        public void Wake() => watch.Wake();

        public void Dispose() => watch.Dispose();
    }
}
