using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Relays;
using Squid.Core.Settings.Caching;
using Squid.IntegrationTests.Helpers;
using StackExchange.Redis;

namespace Squid.IntegrationTests.Services.LiveEvents;

/// <summary>
/// Fidelity: HIGH. Two servers' relays over a real Redis (127.0.0.1:6379, the redis service of the CI workflows; without one the tests fail, they do not skip), one of them behind a proxy that cuts the network and brings it
/// back: what one server changes wakes the other, and no longer than Redis is gone does it not.
/// </summary>
[Collection(SharedRedisCollection.Name)]
public sealed class IntegrationRedisLiveRelay : IDisposable
{
    private const string Options = "abortConnect=False,connectTimeout=1000";

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    private readonly LiveTopic _topic = new("relay-test", Guid.NewGuid().ToString("N"));
    private readonly CuttableTcpProxy _network = new("127.0.0.1", 6379);
    private readonly RedisLiveRelay _relayHere;
    private readonly RedisLiveRelay _relayThere = new(Setting($"127.0.0.1:6379,{Options}"));

    public IntegrationRedisLiveRelay()
    {
        _relayHere = new RedisLiveRelay(Setting($"{_network.Address},{Options}"));

        RequireRedis();
    }

    [Fact]
    public async Task AChange_WakesTheOtherServer_WithoutEchoingToItsOwn()
    {
        var (here, there) = (new LiveSignal(_relayHere), new LiveSignal(_relayThere));
        using var watchHere = here.Watch(_topic);
        using var watchThere = there.Watch(_topic);
        await UntilHeardAsync(from: here, by: watchThere);
        await DrainAsync(watchHere, watchThere);

        here.Changed(_topic);

        (await watchThere.WaitAsync(Soon, CancellationToken.None)).ShouldBeTrue("the other server was told");
        (await watchHere.WaitAsync(Soon, CancellationToken.None)).ShouldBeTrue("this one tells itself");
        (await watchHere.WaitAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None)).ShouldBeFalse("and does not hear its own message once more from Redis");
    }

    [Fact]
    public async Task WhileRedisIsGone_NobodyFails_AndOnceItIsBack_ChangesAreHeardAgain_BothWays()
    {
        var (here, there) = (new LiveSignal(_relayHere), new LiveSignal(_relayThere));
        using var watchHere = here.Watch(_topic);
        using var watchThere = there.Watch(_topic);
        await UntilHeardAsync(from: there, by: watchHere);
        await UntilHeardAsync(from: here, by: watchThere);

        _network.Sever();
        await DrainAsync(watchHere, watchThere);

        there.Changed(_topic);
        (await watchHere.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).ShouldBeFalse("the network is cut: nothing can come through");
        Should.NotThrow(() => here.Changed(_topic));

        _network.Restore();

        await UntilHeardAsync(from: there, by: watchHere);
        await UntilHeardAsync(from: here, by: watchThere);
    }

    [Fact]
    public async Task AServerThatStartsWithoutRedis_HearsTheOthers_OnceItAnswers()
    {
        _network.Sever();
        var (here, there) = (new LiveSignal(_relayHere), new LiveSignal(_relayThere));
        using var watch = here.Watch(_topic);

        there.Changed(_topic);
        (await watch.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None)).ShouldBeFalse("it has no way to Redis yet");

        _network.Restore();

        await UntilHeardAsync(from: there, by: watch);
    }

    // Subscribing, and finding Redis again, take the client a moment of its own, so the change is told until it is heard.
    private async Task UntilHeardAsync(LiveSignal from, ILiveWatch by)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < Soon;)
        {
            from.Changed(_topic);

            if (await by.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None)) return;
        }

        throw new TimeoutException($"A change told on one server was not heard on the other within {Soon.TotalSeconds:0} s. Check that Redis at 127.0.0.1:6379 answers and that 'PUBSUB NUMSUB {RedisLiveRelay.Channel}' counts both servers");
    }

    // Changes told before may still be on their way.
    private static async Task DrainAsync(params ILiveWatch[] watches)
    {
        foreach (var watch in watches)
        {
            while (await watch.WaitAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None))
            {
            }
        }
    }

    private static RedisCacheConnectionStringSetting Setting(string value) => new(new ConfigurationBuilder().Build()) { Value = value };

    private static void RequireRedis()
    {
        using var probe = ConnectionMultiplexer.Connect($"127.0.0.1:6379,{Options}");

        if (!probe.IsConnected)
            throw new InvalidOperationException("Redis is not reachable at 127.0.0.1:6379. These tests are about the real one. Start one locally with: docker run -d --name squid-redis -p 6379:6379 redis:7");
    }

    public void Dispose()
    {
        _relayHere.Dispose();
        _relayThere.Dispose();
        _network.Dispose();
    }
}
