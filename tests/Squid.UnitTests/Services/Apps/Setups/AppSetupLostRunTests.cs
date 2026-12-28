using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Api.Errors;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Settings.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Apps.Setups;

[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class AppSetupLostRunTests
{
    private const int RunId = 770077;

    // Cancelled, waiting, finished or another server's: the renewal cannot tell them apart, and none of them is a fault.
    [Fact]
    public async Task ARunThisServerNoLongerHolds_IsLeftAlone_AndIsNoWarning()
    {
        var store = new Mock<IAppSetupStore>();
        var data = new Mock<IAppSetupDataProvider>();
        var publisher = new Mock<IAppSetupPublisher>();
        var setting = new AppSetupSetting { RenewEvery = TimeSpan.FromMilliseconds(10) };

        store.Setup(s => s.ClaimAsync(RunId, It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(3);
        store.Setup(s => s.RenewAsync(RunId, 3, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        data.Setup(d => d.FindAsync(RunId, It.IsAny<CancellationToken>())).ReturnsAsync(new AppSetupState(new AppSetupRun { Id = RunId, Step = AppSetupStep.Prepare }, null));
        publisher.Setup(p => p.PublishAsync(It.IsAny<AppSetupState>(), 3, It.IsAny<CancellationToken>())).Returns<AppSetupState, int, CancellationToken>(WorkUntilStoppedAsync);

        var logged = await LoggedAsync(() => new AppSetupRunner(store.Object, data.Object, Mock.Of<IAppSetupFetcher>(), publisher.Object, Mock.Of<IAppSetupVerifier>(), new SquidRefusalReader(), setting).AdvanceAsync(RunId, CancellationToken.None));

        logged.Select(e => (e.Level, e.RenderMessage())).ShouldBe([(LogEventLevel.Information, $"App setup: run {RunId} is no longer held by this server (cancelled, waiting, finished or taken over)")]);
        store.Verify(s => s.ReleaseAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
        store.Verify(s => s.FinishAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<AppSetupOutcome>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<AppSetupOutcome> WorkUntilStoppedAsync(AppSetupState run, int claim, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);

        return AppSetupOutcome.Failed("the work was not stopped", null);
    }

    private static async Task<LogEvent[]> LoggedAsync(Func<Task> work)
    {
        var sink = new OfThisRun();
        var original = Log.Logger;

        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();

        try
        {
            await work();
        }
        finally
        {
            Log.Logger = original;
        }

        return sink.Events.ToArray();
    }

    private sealed class OfThisRun : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Properties.TryGetValue("RunId", out var id) && id is ScalarValue { Value: RunId }) Events.Enqueue(logEvent);
        }
    }
}
