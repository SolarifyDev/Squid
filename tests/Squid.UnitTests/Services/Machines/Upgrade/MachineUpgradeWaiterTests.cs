using System.Linq;
using Autofac;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.Machines;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Machines;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Machines;
using Squid.UnitTests.Services.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// When the wait for an agent upgrade ends, and what it tells meanwhile. Nobody speaking up for a minute shows that it was the change, and not the next look of its own, that ended a wait.
/// </summary>
public class MachineUpgradeWaiterTests
{
    private const int MachineId = 7;

    private static readonly LiveTopic Topic = LiveTopic.MachineUpgrade(MachineId);
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);
    private static readonly DateTimeOffset Previous = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset This = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeUpgradeTraces _traces = new();
    private readonly Mock<IUpgradeDispatchMetadataStore> _dispatches = new();
    private readonly Mock<IRequestProvenanceAccessor> _provenance = new();
    private readonly Mock<IAssistantRunAccessor> _run = new();
    private readonly FakeLiveRelay.Channel _servers = new();
    private readonly CallProgress _progress = new();
    private readonly List<string> _told = [];
    private readonly LiveSignal _live;
    private readonly CountingWatcher _watcher;
    private readonly IContainer _services;
    private readonly MachineUpgradePulses _pulses;

    private volatile UpgradeDispatchMetadata _dispatch;

    public MachineUpgradeWaiterTests()
    {
        _live = new LiveSignal(new FakeLiveRelay(_servers));
        _watcher = new CountingWatcher(_live);
        _dispatches.Setup(d => d.ReadAsync(MachineId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _dispatch);
        _provenance.Setup(p => p.Current).Returns(RequestProvenance.Server);

        var builder = new ContainerBuilder();
        builder.RegisterInstance(_traces).As<IUpgradeTracePersistence>();
        builder.RegisterInstance(_dispatches.Object);
        _services = builder.Build();
        _pulses = PulsesEvery(milliseconds: 1);
    }

    // What the machine reports against what Squid knows of the upgrade before (P) and this one (T); "-" is a report without a start.
    [Theory]
    [InlineData(null, null, false, null, MachineUpgradeState.NotReported)]
    [InlineData(null, null, true, null, MachineUpgradeState.Starting)]
    [InlineData("SUCCESS", "P", false, null, MachineUpgradeState.Finished)]
    [InlineData("SUCCESS", "P", false, "P", MachineUpgradeState.NotReported)]
    [InlineData("SUCCESS", "P", true, null, MachineUpgradeState.Starting)]
    [InlineData("IN_PROGRESS", "P", true, null, MachineUpgradeState.Starting)]
    [InlineData("IN_PROGRESS", "T", true, null, MachineUpgradeState.Running)]
    [InlineData("SWAPPED", "T", false, "P", MachineUpgradeState.Running)]
    [InlineData("ROLLING_BACK", "T", false, "P", MachineUpgradeState.Running)]
    [InlineData("SUCCESS", "T", true, null, MachineUpgradeState.Finished)]
    [InlineData("ROLLED_BACK", "T", false, "P", MachineUpgradeState.Finished)]
    [InlineData("FAILED", "T", false, "P", MachineUpgradeState.Finished)]
    [InlineData("SUCCESS", "-", false, null, MachineUpgradeState.Finished)]
    [InlineData("SUCCESS", "-", true, null, MachineUpgradeState.Starting)]
    [InlineData("IN_PROGRESS", "-", true, null, MachineUpgradeState.Running)]
    [InlineData("", "T", false, null, MachineUpgradeState.NotReported)]
    public async Task TheUpgradeBefore_IsNeverTakenForThisOne(string status, string startedAt, bool isBeingSent, string after, MachineUpgradeState expected)
    {
        if (status != null) Report(status, StartOf(startedAt));
        if (isBeingSent) _dispatch = Dispatch(startedAt == "-" ? null : Previous);

        var answer = await WaitAsync(seconds: 1, after: StartOf(after));

        answer.State.ShouldBe(expected);
        (answer.Status != null).ShouldBe(expected is MachineUpgradeState.Running or MachineUpgradeState.Finished);
        answer.AfterStartedAt.ShouldBe(StartOf(after) ?? _dispatch?.PreviousStartedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReport_EndsTheWaitAtOnce_WhicheverServerHeardIt(bool elsewhere)
    {
        var hearer = elsewhere ? new LiveSignal(new FakeLiveRelay(_servers)) : _live;
        Report("IN_PROGRESS", This);
        var wait = WaitAsync();
        await _watcher.SleptAsync(1);

        Report("SWAPPED", This);
        hearer.Changed(Topic);
        await _watcher.SleptAsync(2);
        wait.IsCompleted.ShouldBeFalse("the agent only restarts");

        Report("SUCCESS", This);
        hearer.Changed(Topic);

        (await wait.WaitAsync(Soon)).Status.ShouldBe("SUCCESS");
    }

    [Fact]
    public async Task AReportDuringTheFirstRead_IsNotMissed()
    {
        var pulses = new Mock<IMachineUpgradePulses>();
        pulses.Setup(p => p.ReadAsync(MachineId, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            var read = await _pulses.ReadAsync(MachineId, CancellationToken.None);

            if (read.Trace.Status.Status == "SUCCESS") return read;

            Report("SUCCESS", This);
            _live.Changed(Topic);

            return read;
        });
        Report("IN_PROGRESS", This);

        (await WaitAsync(pulses: pulses.Object).WaitAsync(Soon)).Status.ShouldBe("SUCCESS");
    }

    [Fact]
    public async Task WhoHearsProgress_IsToldTheStepAndTheLogLine_EachOnce_AndCleaned()
    {
        _progress.Listen((message, _) =>
        {
            lock (_told) _told.Add(message);

            return Task.CompletedTask;
        });
        _dispatch = Dispatch(Previous);
        Report("SUCCESS", Previous, "old log", ("B", "Old step"));

        var wait = WaitAsync();
        await _watcher.SleptAsync(1);
        Report("IN_PROGRESS", This, "old log", ("A", "Downloading"));
        _live.Changed(Topic);
        await _watcher.SleptAsync(2);
        _live.Changed(Topic);
        await _watcher.SleptAsync(3);
        Report("SWAPPED", This, "first\nHealthy\u202e\u001b[31m soon\n\n", ("A", "Downloading"), ("B", "Restarting"));
        _live.Changed(Topic);
        await _watcher.SleptAsync(4);
        Report("SUCCESS", This, "first\nDone", ("A", "Downloading"), ("B", "Restarting"), ("B", "Upgraded"));
        _live.Changed(Topic);
        var answer = await wait.WaitAsync(Soon);

        _told.Count.ShouldBe(3);
        _told[0].ShouldBe("Sending the upgrade to 1.9.16 to the agent");
        _told[1].ShouldBe("Upgrading the agent to 1.9.16: Downloading");
        _told[2].ShouldStartWith("Upgrading the agent to 1.9.16: Restarting — Healthy");
        _told[2].ShouldNotContain('\u202e');
        _told[2].ShouldNotContain('\u001b');
        answer.Steps.Select(s => s.Message).ShouldBe(["Downloading", "Restarting", "Upgraded"]);
        answer.LastLogLine.ShouldBe("Done");
    }

    [Fact]
    public async Task ManyWhoWait_ShareEachRead()
    {
        const int callers = 50;
        var pulses = PulsesEvery(milliseconds: 500);
        Report("IN_PROGRESS", This);
        var waits = Enumerable.Range(0, callers).Select(_ => WaitAsync(pulses: pulses)).ToList();
        await _watcher.SleptAsync(callers);
        var before = _traces.Reads.Count;

        _live.Changed(Topic);
        await _watcher.SleptAsync(2 * callers);

        (_traces.Reads.Count - before).ShouldBeLessThan(callers / 2);
        Report("SUCCESS", This);
        _live.Changed(Topic);
        (await Task.WhenAll(waits).WaitAsync(Soon)).ShouldAllBe(u => u.State == MachineUpgradeState.Finished);
    }

    [Fact]
    public async Task AServerWithoutRedis_StillAnswersFromTheReport()
    {
        _dispatches.Setup(d => d.ReadAsync(MachineId, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("Redis"));
        Report("SUCCESS", This);

        (await WaitAsync()).State.ShouldBe(MachineUpgradeState.Finished);
    }

    // The assistant's own call has no HTTP limit; the same call made by a harness on a person's computer has.
    [Theory]
    [InlineData(CallerOrigin.None, false, false)]
    [InlineData(CallerOrigin.Assistant, true, false)]
    [InlineData(CallerOrigin.Assistant, false, true)]
    public async Task OnlyACallInsideTheServer_WaitsLongerThanItAsked_UntilItIsCancelled(CallerOrigin origin, bool httpBound, bool waitsOn)
    {
        _provenance.Setup(p => p.Current).Returns(RequestProvenance.Server with { Origin = origin });
        _run.Setup(r => r.HttpBound).Returns(httpBound);
        Report("IN_PROGRESS", This);
        using var closing = new CancellationTokenSource();

        var wait = WaitAsync(seconds: 1, ct: closing.Token);
        var ended = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(3))) == wait;

        ended.ShouldBe(!waitsOn);
        if (!waitsOn) (await wait).State.ShouldBe(MachineUpgradeState.Running);
        await closing.CancelAsync();
        if (waitsOn) await Should.ThrowAsync<OperationCanceledException>(() => wait.WaitAsync(Soon));
    }

    // Nobody upgrades the machine: "is it done?" is answered after what was asked, also in the server, instead of holding the assistant for minutes.
    [Fact]
    public async Task InTheServer_AMachineWithoutAnUpgrade_IsWaitedForOnlyAsLongAsAsked()
    {
        _provenance.Setup(p => p.Current).Returns(RequestProvenance.Server with { Origin = CallerOrigin.Assistant });

        (await WaitAsync(seconds: 1).WaitAsync(Soon)).State.ShouldBe(MachineUpgradeState.NotReported);
    }

    [Theory]
    [InlineData(true)]    // Squid begins to send it
    [InlineData(false)]   // the machine reports one that somebody else started
    public async Task InTheServer_AnUpgradeThatBeginsMeanwhile_IsFollowedPastWhatWasAsked_ToItsEnd(bool sent)
    {
        _provenance.Setup(p => p.Current).Returns(RequestProvenance.Server with { Origin = CallerOrigin.Assistant });
        var wait = WaitAsync(seconds: 2);
        await _watcher.SleptAsync(1);

        if (sent) _dispatch = Dispatch(Previous);
        else Report("IN_PROGRESS", This);
        _live.Changed(Topic);

        (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(4)))).ShouldNotBe(wait);
        Report("SUCCESS", This);
        _live.Changed(Topic);
        (await wait.WaitAsync(Soon)).State.ShouldBe(MachineUpgradeState.Finished);
    }

    private MachineUpgradePulses PulsesEvery(int milliseconds) => new(_services, new MachineUpgradeWaitSetting { ReadGapMilliseconds = milliseconds });

    private static DateTimeOffset? StartOf(string run) => run switch { "P" => Previous, "T" => This, _ => null };

    private static UpgradeDispatchMetadata Dispatch(DateTimeOffset? previous) => new() { TargetVersion = "1.9.16", PreviousStartedAt = previous };

    private void Report(string status, DateTimeOffset? startedAt, string log = "", params (string Phase, string Message)[] steps) => _traces.SaveAsync(MachineId, new UpgradeTraceSnapshot
    {
        Status = new UpgradeStatusPayload { Status = status, StartedAt = startedAt, TargetVersion = "1.9.16" },
        Events = steps.Select(s => new UpgradeEvent { Phase = s.Phase, Kind = "step", Message = s.Message }).ToList(),
        Log = log
    }, CancellationToken.None);

    private Task<MachineUpgradeProgressDto> WaitAsync(int seconds = 25, DateTimeOffset? after = null, IMachineUpgradePulses pulses = null, CancellationToken ct = default)
        => new MachineUpgradeWaiter(pulses ?? _pulses, new CallWaiter(_watcher, new LiveEventSetting { FallbackReadMilliseconds = 60_000 }, _progress, _provenance.Object, _run.Object), new MachineUpgradeWaitSetting()).WaitAsync(new WaitMachineUpgradeRequest { MachineId = MachineId, WaitSeconds = seconds, AfterStartedAt = after }, ct);
}
