using System.Linq;
using System.Text.Json;
using Autofac;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Models.Machines;
using Squid.UnitTests.Services.LiveEvents;
using Squid.UnitTests.Services.Machines.HealthCheck;

namespace Squid.UnitTests.Services.Machines.Upgrade;

public sealed class MachineUpgradeFeedTests
{
    private const int MachineId = 42;

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private readonly FakeUpgradeTraces _traces = new();
    private readonly LiveSignal _signal = new(new FakeLiveRelay());
    private readonly LiveEventSetting _setting = new() { FallbackReadMilliseconds = 3_600_000 };
    private readonly CancellationTokenSource _leaving = new();

    private IContainer Services()
    {
        var builder = new ContainerBuilder();

        builder.RegisterInstance(_traces).As<IUpgradeTracePersistence>();

        return builder.Build();
    }

    private IAsyncEnumerator<LiveEvent> Follow() => new MachineUpgradeFeed(Services(), _signal, _setting).FollowAsync(MachineId, _leaving.Token).GetAsyncEnumerator(_leaving.Token);

    private static async Task<MachineUpgradeLiveDto> NextAsync(IAsyncEnumerator<LiveEvent> feed)
    {
        (await feed.MoveNextAsync().AsTask().WaitAsync(Soon)).ShouldBeTrue();
        feed.Current.Name.ShouldBe(LiveEventNames.Snapshot);

        return JsonSerializer.Deserialize<MachineUpgradeLiveDto>(feed.Current.Data.Span, JsonSerializerOptions.Web);
    }

    private void Save(string log, params UpgradeEvent[] events) => _traces.SaveAsync(MachineId, new UpgradeTraceSnapshot { Log = log, Events = events }, CancellationToken.None);

    private void Report(string log, params UpgradeEvent[] events)
    {
        Save(log, events);
        _signal.Changed(LiveTopic.MachineUpgrade(MachineId));
    }

    [Fact]
    public async Task AFollower_GetsWhatIsKnownAtOnce_AndAllOfItAgainWhenItChanged()
    {
        await using var feed = Follow();

        (await NextAsync(feed)).ShouldSatisfyAllConditions(first => first.Events.ShouldBeEmpty(), first => first.Log.ShouldBeEmpty(), first => first.Resumed.ShouldBeFalse());

        Report("Downloading", new UpgradeEvent { Phase = "A", Kind = "start", Message = "Upgrade started", Timestamp = DateTimeOffset.UnixEpoch });

        var second = await NextAsync(feed);

        second.Log.ShouldBe("Downloading");
        second.Events.ShouldHaveSingleItem().ShouldSatisfyAllConditions(e => e.Phase.ShouldBe("A"), e => e.Kind.ShouldBe("start"), e => e.Message.ShouldBe("Upgrade started"), e => e.Timestamp.ShouldBe(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task AReadThatFindsNothingNew_SendsNothing()
    {
        await using var feed = Follow();

        await NextAsync(feed);

        var next = feed.MoveNextAsync().AsTask();

        Report(string.Empty);
        await Task.Delay(200);

        next.IsCompleted.ShouldBeFalse();
        Report("Downloading");
        (await next.WaitAsync(Soon)).ShouldBeTrue();
    }

    // Another server did the reading, or Redis is down: slower, never missed.
    [Fact]
    public async Task AChangeNobodyTellsOf_IsReadAfterTheFallbackTime()
    {
        _setting.FallbackReadMilliseconds = 50;

        await using var feed = Follow();

        await NextAsync(feed);
        Save("Downloading");

        (await NextAsync(feed)).Log.ShouldBe("Downloading");
    }

    // Looking again when nothing is new must not bring the whole log each time.
    [Fact]
    public async Task WhatAFollowerHas_IsNotReadAgain()
    {
        _setting.FallbackReadMilliseconds = 10;
        Save("Downloading");

        await using var feed = Follow();

        await NextAsync(feed);

        var next = feed.MoveNextAsync().AsTask();

        await SweepClock.WaitUntilAsync(() => _traces.Reads.Count >= 4, "a few looks more");
        _traces.Reads.Count(brought => brought).ShouldBe(1);
        next.IsCompleted.ShouldBeFalse();

        await _leaving.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task AFailedRead_EndsNothing_AndTheNextOneBringsTheNews()
    {
        _setting.FallbackReadMilliseconds = 10;
        Save("Downloading");
        _traces.Failure = new TimeoutException("the database is away");

        await using var feed = Follow();

        (await NextAsync(feed)).Log.ShouldBeEmpty();
        _traces.Failure = null;
        (await NextAsync(feed)).Log.ShouldBe("Downloading");
    }

    [Fact]
    public async Task AFollowerThatLeaves_IsForgotten()
    {
        await using (var feed = Follow())
        {
            await NextAsync(feed);

            var next = feed.MoveNextAsync().AsTask();

            await _leaving.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => next);
        }

        _signal.Watched.ShouldBeEmpty();
    }
}
