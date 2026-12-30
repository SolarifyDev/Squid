using Microsoft.Extensions.Configuration;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.Caching;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// The real Redis for a test container. The suite's own settings name none, and the container then does without: a test about two servers that forgets this one passes on the reads every server does by itself now and then. Use it
/// only in <see cref="SharedRedisCollection"/>.
/// </summary>
public static class TestRedis
{
    private static readonly string ConnectionString = Environment.GetEnvironmentVariable("SQUID_TEST_REDIS_CONN_STRING") ?? "127.0.0.1:6379,password=,ssl=False,abortConnect=False,syncTimeout=5000,allowAdmin=true";

    public static void Register(ContainerBuilder builder) => builder.RegisterInstance(Setting);

    public static RedisCacheConnectionStringSetting Setting => new(new ConfigurationBuilder().Build()) { Value = ConnectionString };

    /// <summary>Until what one server says is heard on the other: both connect in the background, and what is said before is lost.</summary>
    public static async Task UntilHeardAsync(ILiveSignal from, ILiveWatcher by)
    {
        var topic = new LiveTopic("connection-test", Guid.NewGuid().ToString("N"));
        using var watch = by.Watch(topic);

        for (var i = 0; i < 100; i++)
        {
            from.Changed(topic);

            if (await watch.WaitAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None)) return;
        }

        throw new TimeoutException($"A change told on one server was not heard on the other within 30 s. Is Redis up? Asked: {ConnectionString.Split(',')[0]}");
    }
}
