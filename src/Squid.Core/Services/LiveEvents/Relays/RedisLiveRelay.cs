using Squid.Core.Settings.Caching;
using StackExchange.Redis;

namespace Squid.Core.Services.LiveEvents.Relays;

/// <summary>
/// The relay over Redis publish/subscribe, on a connection of its own that is made on first use and never waited for: with Redis down a change is simply not relayed, and the client connects and subscribes again by itself once
/// Redis is back.
/// </summary>
public sealed class RedisLiveRelay(RedisCacheConnectionStringSetting connectionString) : ILiveRelay, IDisposable
{
    internal static readonly RedisChannel Channel = RedisChannel.Literal("squid:live-events");

    private readonly string _server = Guid.NewGuid().ToString("N");
    private readonly Lazy<Task<ConnectionMultiplexer>> _connection = new(() => ConnectAsync(connectionString.Value));

    private bool HasRedis => !string.IsNullOrWhiteSpace(connectionString.Value);

    public void Send(LiveTopic topic)
    {
        if (HasRedis) _ = SendAsync(topic);
    }

    public void Listen(Action<LiveTopic> changedElsewhere)
    {
        if (HasRedis) _ = ListenAsync(changedElsewhere);
    }

    private async Task SendAsync(LiveTopic topic)
    {
        try
        {
            var connection = await _connection.Value.ConfigureAwait(false);

            await connection.GetSubscriber().PublishAsync(Channel, Write(topic), CommandFlags.FireAndForget).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Live events: a change of {Topic} was not relayed", topic);
        }
    }

    // The client keeps a subscription that could not be made yet, and makes it when it connects.
    private async Task ListenAsync(Action<LiveTopic> changedElsewhere)
    {
        try
        {
            var connection = await _connection.Value.ConfigureAwait(false);

            await connection.GetSubscriber().SubscribeAsync(Channel, (_, message) => Hear(message, changedElsewhere)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Live events: not subscribed to the other servers' changes yet; until Redis answers, their work is read again every few seconds");
        }
    }

    private void Hear(RedisValue message, Action<LiveTopic> changedElsewhere)
    {
        if (Read(message, out var server) is { } topic && server != _server) changedElsewhere(topic);
    }

    private string Write(LiveTopic topic) => $"{_server}|{topic.Kind}|{topic.Id}";

    private static LiveTopic? Read(RedisValue message, out string server)
    {
        var parts = message.ToString().Split('|', 3);

        server = parts[0];

        return parts.Length == 3 ? new LiveTopic(parts[1], parts[2]) : null;
    }

    private static Task<ConnectionMultiplexer> ConnectAsync(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);

        options.AbortOnConnectFail = false;

        return ConnectionMultiplexer.ConnectAsync(options);
    }

    public void Dispose()
    {
        if (_connection is { IsValueCreated: true, Value: { IsCompletedSuccessfully: true } connection }) connection.Result.Dispose();
    }
}
