using System.Collections.Concurrent;
using System.Linq;
using Autofac;
using Microsoft.Extensions.Time.Testing;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.ServerTask.Lease;

/// <summary>
/// A run gives its lease up at the very moment a renewal answers. The answer is there before the keeper begins to wait for it, which is the one case in which the end of the wait does not hide it. On a clock
/// of its own, so nothing here depends on how busy the machine is.
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public class ServerTaskLeaseReleaseTests : IDisposable
{
    private const string Run = "host:1:proc/release-test";
    private const int TaskId = 90417;

    private readonly Mock<IServerTaskLeaseDataProvider> _provider = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ServerTaskLeaseOptions _options = new() { RenewInterval = TimeSpan.FromSeconds(15), Stale = TimeSpan.FromSeconds(120) };
    private readonly ConcurrentQueue<LogEvent> _logged = new();
    private readonly ILogger _loggerBefore = Log.Logger;
    private readonly IContainer _container;

    public ServerTaskLeaseReleaseTests()
    {
        var builder = new ContainerBuilder();

        builder.RegisterInstance(_provider.Object).As<IServerTaskLeaseDataProvider>();
        _container = builder.Build();
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(new Sink(_logged)).CreateLogger();
    }

    public void Dispose()
    {
        Log.Logger = _loggerBefore;
        _container.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARenewalThatFindsNothing_AfterTheRunReleased_IsNoLoss_AndWarnsOfNothing(bool silentForLong)
    {
        var lease = await RenewOnceAsync(during: l =>
        {
            l.Release();

            if (silentForLong) _time.Advance(_options.Stale);
        });

        // Stopped already, so this only waits until the keeper is done with the answer.
        await lease.DisposeAsync();

        lease.IsLost.ShouldBeFalse("the run cleared the lease itself");
        lease.LostToken.IsCancellationRequested.ShouldBeFalse();
        Warnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARenewalThatFindsNothing_WithoutARelease_IsALoss()
    {
        await using var lease = await RenewOnceAsync(during: _ => { });

        // No dispose before this: it would be a release too.
        await Should.ThrowAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(30), lease.LostToken));

        lease.IsLost.ShouldBeTrue();
        lease.LostToken.IsCancellationRequested.ShouldBeTrue();
        Warnings().Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARunThatFencesItselfDuringARenewal_HasLostItsLease()
    {
        await using var lease = await RenewOnceAsync(during: l => l.Fence());

        lease.IsLost.ShouldBeTrue();
        lease.LostToken.IsCancellationRequested.ShouldBeTrue();
    }

    // Holds the lease, lets one interval pass, and answers the renewal with "nothing updated" after the run did something.
    private async Task<IServerTaskLease> RenewOnceAsync(Action<IServerTaskLease> during)
    {
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IServerTaskLease lease = null;

        _provider.Setup(p => p.AcquireAsync(TaskId, Run, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        _provider.Setup(p => p.RenewAsync(TaskId, Run, It.IsAny<CancellationToken>())).Returns(() =>
        {
            during(lease);
            renewed.TrySetResult();

            return Task.FromResult(0);
        });

        lease = new ServerTaskLeaseKeeper(_container, _time, _options).Start(TaskId, Run);
        _time.Advance(_options.RenewInterval);

        await renewed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        return lease;
    }

    // Other tests log at the same time: only what is about this task counts.
    private List<LogEvent> Warnings() => _logged.Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains($"{TaskId}")).ToList();

    private sealed class Sink(ConcurrentQueue<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Enqueue(logEvent);
    }
}
