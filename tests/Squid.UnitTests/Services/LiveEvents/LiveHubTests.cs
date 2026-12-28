using System.Diagnostics;
using System.Linq;
using Autofac;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

/// <summary>Following a piece of work: one reading loop per piece of work and server however many follow it, nothing lost, doubled or out of order, and nothing kept for a reader who does not keep up.</summary>
public class LiveHubTests : IDisposable
{
    private readonly FakeWork _work = new();
    private readonly FakeLiveRelay.Channel _redis = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly List<IDisposable> _servers = [];

    [Fact]
    public async Task TheFirstEvent_IsTheWorkAsItIs()
    {
        _work.Step(1, "Running");
        _work.Print(5);

        var reader = Follow(Server(), tail: 3);
        await reader.UntilAsync(r => r.Events.Count > 0, "a snapshot");

        reader.State.ShouldBe("Executing");
        reader.StepOf(1).ShouldBe("Running");
        reader.Lines.ShouldBe([3, 4, 5]);
        reader.Cursor.ShouldBe(5);
        reader.Events.ShouldBe([LiveEventNames.Snapshot]);
    }

    [Fact]
    public async Task AChange_ReachesEveryReader_WithOneRead()
    {
        var server = Server(fallbackMilliseconds: 60_000);
        var readers = Enumerable.Range(0, 50).Select(_ => Follow(server)).ToList();
        foreach (var reader in readers) await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");
        var before = _work.Reads;

        _work.Print(2);
        _work.Step(1, "Success");
        server.Signal.Changed(FakeWork.Topic);

        foreach (var reader in readers) await reader.UntilAsync(r => r.Lines.Count == 2 && r.StepOf(1) == "Success", "the change");
        (_work.Reads - before).ShouldBe(1, "a change is read once for all readers of this server");
        before.ShouldBe(1, "all of them together opened the work once");
    }

    [Fact]
    public async Task ManyChangesInARow_AreReadTogether()
    {
        const int gap = 200;
        var server = Server(fallbackMilliseconds: 60_000, gapMilliseconds: gap);
        var reader = Follow(server);
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");
        var (before, clock) = (_work.Reads, Stopwatch.StartNew());

        for (var i = 0; i < 50; i++)
        {
            _work.Print();
            server.Signal.Changed(FakeWork.Topic);
            await Task.Delay(5);
        }

        await reader.UntilAsync(r => r.Lines.Count == 50, "all lines");
        (_work.Reads - before).ShouldBeLessThanOrEqualTo((int)(clock.ElapsedMilliseconds / gap) + 2, "one read each gap, not one per change");
    }

    [Fact]
    public async Task AChangeNobodyToldThisServerOf_IsReadByTheFallback()
    {
        var reader = Follow(Server(fallbackMilliseconds: 50));
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        _work.Print();

        await reader.UntilAsync(r => r.Lines.Count == 1, "the line, without any signal");
    }

    [Fact]
    public async Task ItsEnd_IsTheLastEvent_AfterEveryLine()
    {
        var server = Server(fallbackMilliseconds: 60_000, rememberedLines: 10);
        var reader = Follow(server);
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        _work.Print(35);
        _work.Become("Success", finished: true);
        server.Signal.Changed(FakeWork.Topic);

        await reader.UntilDoneAsync();
        reader.State.ShouldBe("Success");
        reader.Lines.ShouldBe(Enumerable.Range(1, 35).Select(i => (long)i), "the log is longer than one page, and is sent whole before the end");
        reader.Events[^1].ShouldBe(LiveEventNames.Finished);
        reader.Events.Count(e => e == LiveEventNames.Finished).ShouldBe(1);
    }

    [Fact]
    public async Task WorkThatIsOver_GivesASnapshotAndItsEnd()
    {
        _work.Print(3);
        _work.Become("Failed", finished: true);

        var reader = Follow(Server());
        await reader.UntilDoneAsync();

        reader.Events.ShouldBe([LiveEventNames.Snapshot, LiveEventNames.Finished]);
        reader.Lines.ShouldBe([1, 2, 3]);
        reader.State.ShouldBe("Failed");
    }

    [Fact]
    public async Task WorkThatIsNotThere_EndsWithoutAnEvent()
    {
        _work.Disappear();

        var reader = Follow(Server());
        await reader.UntilDoneAsync();

        reader.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task WorkThatIsDeletedWhileFollowed_EndsTheStream()
    {
        var server = Server();
        var reader = Follow(server);
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        _work.Disappear();
        server.Signal.Changed(FakeWork.Topic);

        await reader.UntilDoneAsync();
        reader.Events.ShouldNotContain(LiveEventNames.Finished);
    }

    [Theory]
    [InlineData(4L, null, "5,6,7,8,9,10,11,12", true)]            // remembered: the rest, in one snapshot
    [InlineData(0L, null, "1,2,3,4,5,6,7,8,9,10,11,12", true)]    // older than what is remembered: the rest by the page
    [InlineData(4L, 3, "10,11,12", false)]                        // further behind than the reader wants to catch up: start over
    [InlineData(10L, 3, "11,12", true)]
    [InlineData(12L, null, "", true)]                             // nothing missed
    [InlineData(99L, null, "3,4,5,6,7,8,9,10,11,12", false)]      // a cursor this work never gave: start over
    public async Task AReaderWhoReturns_ContinuesFromItsCursor(long after, int? tail, string expected, bool resumed)
    {
        _work.Print(12);

        var reader = Follow(Server(rememberedLines: 10), after, tail);
        await reader.UntilAsync(r => string.Join(",", r.Lines) == expected && r.Events.Count > 0, $"lines {expected}");

        reader.Lines.Count.ShouldBe(expected.Length == 0 ? 0 : expected.Split(',').Length);
        reader.Resumed.ShouldBe(resumed);
        reader.Cursor.ShouldBe(12);
    }

    [Fact]
    public async Task AReaderAheadOfThisServer_IsAnsweredFromAFreshRead()
    {
        // It comes from another server, which had read further; this one was told nothing (Redis is down).
        var server = Server(fallbackMilliseconds: 60_000);
        _work.Print(3);
        var other = Follow(server);
        await other.UntilAsync(r => r.Lines.Count == 3, "the first three lines");
        _work.Print(2);

        var returning = Follow(server, after: 5);
        await returning.UntilAsync(r => r.Events.Count == 1, "the snapshot");
        _work.Print();
        server.Signal.Changed(FakeWork.Topic);
        await returning.UntilAsync(r => r.Lines.Count > 0, "the next line");

        returning.Resumed.ShouldBe(true);
        returning.Lines.ShouldBe([6], "lines 4 and 5 are what it already had");
        await other.UntilAsync(r => r.Lines.Count == 6, "all lines");
    }

    [Theory]
    [InlineData(null)]      // it takes everything: the rest by the page
    [InlineData(5)]         // it takes the last five: start over
    public async Task AReaderWhoDoesNotKeepUp_IsNotWaitedFor_AndGetsANewSnapshot(int? tail)
    {
        var server = Server(rememberedLines: 10, queueKilobytes: 1);
        var slow = Follow(server, after: 0, tail, holding: true);
        var quick = Follow(server, after: 0);
        await slow.UntilAsync(r => r.Events.Count == 1, "its first event");

        for (var i = 1; i <= 40; i++)
        {
            _work.Print();
            server.Signal.Changed(FakeWork.Topic);
            var seen = i;
            await quick.UntilAsync(r => r.Lines.Count == seen, $"line {seen}, however slow another reader is");
        }

        slow.Release();

        await slow.UntilAsync(r => r.Cursor == 40, "the last line");
        slow.Lines.ShouldBe(tail == null ? Enumerable.Range(1, 40).Select(i => (long)i) : Enumerable.Range(36, 5).Select(i => (long)i));
        slow.Events.Count(e => e == LiveEventNames.Snapshot).ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task ASnapshotLargerThanMayWait_IsStillGiven()
    {
        var server = Server(queueKilobytes: 1);
        _work.Print(200);

        var reader = Follow(server);
        await reader.UntilAsync(r => r.Lines.Count == 200, "the whole snapshot");
        _work.Print();
        server.Signal.Changed(FakeWork.Topic);
        await reader.UntilAsync(r => r.Lines.Count == 201, "the next line");

        reader.Events.ShouldBe([LiveEventNames.Snapshot, LiveEventNames.Change]);
    }

    [Fact]
    public async Task WhenTheLastReaderLeaves_TheWorkIsNotReadAnyMore()
    {
        var server = Server(fallbackMilliseconds: 20);
        using var leaving = new CancellationTokenSource();
        var first = Follow(server, ct: leaving.Token);
        var second = Follow(server, ct: leaving.Token);
        await first.UntilAsync(r => r.Events.Count == 1, "the snapshot");
        await second.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        await leaving.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(first.Done);
        await Should.ThrowAsync<OperationCanceledException>(second.Done);

        server.Hub.Followed.ShouldBeEmpty();
        await Task.Delay(100);
        var reads = _work.Reads;
        await Task.Delay(300);
        _work.Reads.ShouldBe(reads);
        server.Signal.Watched.ShouldBeEmpty("its subscription to the work is gone too");
    }

    [Fact]
    public async Task AReadThatFails_IsTriedAgain_AndLosesNothing()
    {
        var server = Server(fallbackMilliseconds: 50);
        var reader = Follow(server);
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        _work.FailNextReads(3);
        _work.Print(2);
        server.Signal.Changed(FakeWork.Topic);

        await reader.UntilAsync(r => r.Lines.Count == 2, "the lines, after the failed reads");
        reader.Lines.ShouldBe([1, 2]);
    }

    [Fact]
    public async Task TheFirstReadFailing_KeepsTheReaderWaiting()
    {
        _work.FailNextReads(2);
        _work.Print();

        var reader = Follow(Server(fallbackMilliseconds: 50));

        await reader.UntilAsync(r => r.Lines.Count == 1, "the line, after the failed reads");
    }

    [Fact]
    public async Task ALineStoredLate_IsSentBeforeTheEnd()
    {
        // A server that was frozen while another took its work over stores its last lines late, with numbers below those already read.
        var server = Server(fallbackMilliseconds: 60_000);
        _work.Print(3);
        _work.Forget(2);
        var reader = Follow(server);
        await reader.UntilAsync(r => r.Lines.Count == 2, "lines 1 and 3");

        _work.PrintLate(2);
        _work.Print();
        _work.Become("Success", finished: true);
        server.Signal.Changed(FakeWork.Topic);

        await reader.UntilDoneAsync();
        reader.Lines.Order().ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task OnTwoServers_EachReadsAChangeOnce_AndEveryReaderSeesIt()
    {
        var servers = new[] { Server(fallbackMilliseconds: 60_000), Server(fallbackMilliseconds: 60_000) };
        var readers = servers.SelectMany(server => Enumerable.Range(0, 5).Select(_ => Follow(server))).ToList();
        foreach (var reader in readers) await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");
        var before = _work.Reads;

        _work.Print();
        servers[0].Signal.Changed(FakeWork.Topic);

        foreach (var reader in readers) await reader.UntilAsync(r => r.Lines.Count == 1, "the line written on the first server");
        (_work.Reads - before).ShouldBe(2);
    }

    [Fact]
    public async Task WithTheRelayDown_AnotherServerIsSlower_NeverWrong()
    {
        var writing = Server();
        var other = Server(fallbackMilliseconds: 100);
        var reader = Follow(other);
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        _redis.Down = true;
        _work.Print(3);
        writing.Signal.Changed(FakeWork.Topic);

        await reader.UntilAsync(r => r.Lines.Count == 3, "the lines, by the fallback");
        reader.Lines.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task TheReadingLoop_DoesNotRunAsTheFirstReader()
    {
        // The request of whoever opens the work first (its sign-in, its HttpContext) must not become that of a loop which serves everyone and outlives the request.
        var ambient = new AsyncLocal<string> { Value = "the first reader's request" };
        var seen = new List<string>();
        _work.DuringRead = () =>
        {
            lock (seen) seen.Add(ambient.Value);
            return Task.CompletedTask;
        };

        var reader = Follow(Server());
        await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");

        lock (seen) seen.ShouldAllBe(value => value == null);
    }

    private FakeReader Follow(TestServer server, long? after = null, int? tail = null, bool holding = false, CancellationToken ct = default)
        => FakeReader.Of(server.Hub.FollowAsync(FakeWork.Topic, after, tail, ct == default ? _closing.Token : ct), holding);

    private TestServer Server(int fallbackMilliseconds = 1000, int gapMilliseconds = 1, int rememberedLines = 1000, int queueKilobytes = 1000)
    {
        var builder = new ContainerBuilder();
        var setting = new LiveEventSetting { FallbackReadMilliseconds = fallbackMilliseconds, MinReadGapMilliseconds = gapMilliseconds, RememberedLines = rememberedLines, ViewerQueueKilobytes = queueKilobytes };

        builder.RegisterInstance(setting);
        builder.RegisterInstance(new FakeLiveRelay(_redis)).As<ILiveRelay>();
        builder.RegisterInstance(_work).As<ILiveSource>().ExternallyOwned();
        builder.RegisterType<LiveSignal>().AsSelf().AsImplementedInterfaces().SingleInstance();
        builder.RegisterType<LiveHub>().AsSelf().AsImplementedInterfaces().SingleInstance();

        var container = builder.Build();
        _servers.Add(container);

        return new TestServer(container.Resolve<LiveHub>(), container.Resolve<LiveSignal>());
    }

    public void Dispose()
    {
        _closing.Cancel();

        foreach (var server in _servers) server.Dispose();
    }

    private sealed record TestServer(LiveHub Hub, LiveSignal Signal);
}
