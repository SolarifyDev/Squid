using System.Linq;
using Squid.Core.Services.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

/// <summary>Whoever writes says that a piece of work changed; whoever waits for that work wakes, on this server and through the relay on every other.</summary>
public class LiveSignalTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);
    private static readonly LiveTopic Task1 = LiveTopic.ServerTask(1);
    private static readonly LiveTopic Task2 = LiveTopic.ServerTask(2);

    private readonly FakeLiveRelay _relay = new();

    [Fact]
    public async Task AChange_WakesEveryoneWaitingForThatWork()
    {
        var signal = new LiveSignal(_relay);
        using var first = signal.Watch(Task1);
        using var second = signal.Watch(Task1);

        var waits = new[] { first.WaitAsync(Long, CancellationToken.None), second.WaitAsync(Long, CancellationToken.None) };
        signal.Changed(Task1);

        (await Task.WhenAll(waits)).ShouldAllBe(woken => woken);
    }

    [Fact]
    public async Task ChangesBeforeTheWait_AreKept_AsOne()
    {
        var signal = new LiveSignal(_relay);
        using var watch = signal.Watch(Task1);

        signal.Changed(Task1);
        signal.Changed(Task1);
        signal.Changed(Task1);

        (await watch.WaitAsync(Long, CancellationToken.None)).ShouldBeTrue();
        (await watch.WaitAsync(Short, CancellationToken.None)).ShouldBeFalse("changes that pile up are one reason to read, not three");
    }

    [Fact]
    public async Task AChangeOfOtherWork_WakesNobody()
    {
        var signal = new LiveSignal(_relay);
        using var watch = signal.Watch(Task1);

        signal.Changed(Task2);

        (await watch.WaitAsync(Short, CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task ACancelledWait_Throws()
    {
        var signal = new LiveSignal(_relay);
        using var watch = signal.Watch(Task1);
        using var cancel = new CancellationTokenSource(Short);

        await Should.ThrowAsync<OperationCanceledException>(() => watch.WaitAsync(Long, cancel.Token));
    }

    [Fact]
    public void AWatchThatEnded_IsForgotten()
    {
        var signal = new LiveSignal(_relay);

        signal.Watch(Task1).Dispose();
        using var kept = signal.Watch(Task2);

        signal.Watched.ShouldBe([Task2]);
    }

    [Fact]
    public async Task OnTwoServers_AChangeOnOne_WakesTheOther_AndIsNotSentBack()
    {
        var channel = new FakeLiveRelay.Channel();
        var here = new LiveSignal(new FakeLiveRelay(channel));
        var there = new LiveSignal(new FakeLiveRelay(channel));
        using var watchHere = here.Watch(Task1);
        using var watchThere = there.Watch(Task1);

        here.Changed(Task1);

        (await watchHere.WaitAsync(Long, CancellationToken.None)).ShouldBeTrue();
        (await watchThere.WaitAsync(Long, CancellationToken.None)).ShouldBeTrue();
        channel.Sent.ShouldBe([Task1]);
    }

    [Fact]
    public async Task ARelayThatFails_NeverReachesTheWriter()
    {
        var signal = new LiveSignal(new FakeLiveRelay { Broken = true });
        using var watch = signal.Watch(Task1);

        Should.NotThrow(() => signal.Changed(Task1));

        (await watch.WaitAsync(Long, CancellationToken.None)).ShouldBeTrue("this server's own readers wake without the relay");
    }

    [Fact]
    public void TheRelayIsListenedTo_Once_FromTheFirstWatch()
    {
        var signal = new LiveSignal(_relay);
        _relay.Listeners.ShouldBe(0, "a server where nobody follows anything needs no subscription");

        using var first = signal.Watch(Task1);
        using var second = signal.Watch(Task2);

        _relay.Listeners.ShouldBe(1);
    }
}
