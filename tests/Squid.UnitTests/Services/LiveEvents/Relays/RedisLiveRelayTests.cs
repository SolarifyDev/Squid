using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Relays;
using Squid.Core.Settings.Caching;

namespace Squid.UnitTests.Services.LiveEvents.Relays;

/// <summary>Without a Redis, or with one that does not answer, whoever writes a change goes on as if there were no relay. What it does with a real Redis is an integration test.</summary>
public class RedisLiveRelayTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("silent")]
    public void AWriter_NeverWaitsForRedis_NorHearsOfIt(string redis)
    {
        // Takes the connection and never says a word: whoever waited for it would wait the five minutes.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();

        using var relay = new RedisLiveRelay(Setting(redis == "silent" ? $"{silent.LocalEndpoint},connectTimeout=300000" : redis));
        var clock = Stopwatch.StartNew();

        relay.Listen(_ => { });
        for (var i = 0; i < 100; i++) relay.Send(LiveTopic.ServerTask(i));

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1));
    }

    private static RedisCacheConnectionStringSetting Setting(string value) => new(new ConfigurationBuilder().Build()) { Value = value };
}
