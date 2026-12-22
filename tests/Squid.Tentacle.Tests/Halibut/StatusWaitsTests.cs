using System.Diagnostics;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Halibut;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.Tests.Support;

namespace Squid.Tentacle.Tests.Halibut;

[Trait("Category", TentacleTestCategories.Core)]
public sealed class StatusWaitsTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private readonly News _news = new();
    private readonly CancellationTokenSource _closing = new();

    [Fact]
    public async Task AHeldCall_EndsAsSoonAsThereIsNews()
    {
        var waits = Waits(connections: 5);

        var held = waits.HoldAsync(Ask(30_000), CancellationToken.None);
        await Task.Delay(200);
        held.IsCompleted.ShouldBeFalse("there is nothing to say yet");
        _news.Any = true;

        (await held.WaitAsync(Soon)).ShouldBeTrue();
    }

    [Fact]
    public async Task AHeldCall_EndsWithTheWait_AndMayBeAskedAgainAtOnce()
    {
        var started = Stopwatch.GetTimestamp();

        (await Waits(connections: 5).HoldAsync(Ask(300), CancellationToken.None).WaitAsync(Soon)).ShouldBeTrue();

        Stopwatch.GetElapsedTime(started).ShouldBeGreaterThan(TimeSpan.FromMilliseconds(250));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(5000, false)]
    public async Task ACall_IsAnsweredAtOnce_WhenNobodyAskedToWait_OrTheScriptIsNotInMemory(int wait, bool canTell)
    {
        _news.CanTell = canTell;

        var answered = Waits(connections: 5).HoldAsync(Ask(wait), CancellationToken.None);

        answered.IsCompleted.ShouldBeTrue();
        (await answered).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    [InlineData(5, 3)]
    [InlineData(8, 6)]
    public async Task APollingAgent_AlwaysKeepsTwoConnectionsFree(int connections, int held)
    {
        var waits = Waits(connections);

        var calls = Enumerable.Range(0, connections).Select(_ => waits.HoldAsync(Ask(30_000), CancellationToken.None)).ToList();

        calls.Count(c => !c.IsCompleted).ShouldBe(held);
        _news.Any = true;
        (await Task.WhenAll(calls).WaitAsync(Soon)).Count(waited => waited).ShouldBe(held);

        _news.Any = false;
        (await waits.HoldAsync(Ask(60), CancellationToken.None).WaitAsync(Soon)).ShouldBe(held > 0, "a call that found no place must not take one");
    }

    [Fact]
    public async Task APlace_IsFreeAgainAfterTheCall()
    {
        var waits = Waits(connections: 3);

        for (var i = 0; i < 3; i++) (await waits.HoldAsync(Ask(60), CancellationToken.None).WaitAsync(Soon)).ShouldBeTrue();
    }

    [Fact]
    public async Task AnAgentThatShutsDown_LetsGoOfItsHeldCalls()
    {
        var held = Waits(connections: 5).HoldAsync(Ask(30_000), CancellationToken.None);

        _closing.Cancel();

        (await held.WaitAsync(Soon)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(15_000, 15)]
    [InlineData(600_000, 30)]
    public void NoServer_CanHoldACallForLongerThanHalfAMinute(int asked, int seconds)
    {
        StatusWaits.LimitFor(Ask(asked)).ShouldBe(TimeSpan.FromSeconds(seconds));
    }

    private StatusWaits Waits(int connections)
    {
        var waits = new StatusWaits(_news, _closing.Token);
        waits.LimitTo(connections);

        return waits;
    }

    private static ScriptStatusRequestV2 Ask(int wait) => new(new ScriptTicket("t"), 0) { WaitMilliseconds = wait };

    private sealed class News : IScriptNews
    {
        public volatile bool Any;

        public bool CanTell { get; set; } = true;

        public bool CanTellNews(ScriptTicket ticket) => CanTell;

        public bool HasNews(ScriptTicket ticket, long lastLogSequence) => Any;
    }
}
