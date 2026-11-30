using System.Collections.Concurrent;
using Squid.Core.Settings.ApiKeys;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>
/// Per-replica throttle on <c>last_used_at</c> writes: lets one write per key through each <see cref="ApiKeySetting.LastUsedWriteInterval"/>.
/// Replicas do not share it; the conditional update in <see cref="ApiKeyAuthenticationService"/> keeps the column to one write per interval across them.
/// </summary>
public sealed class ApiKeyUsageGate : ISingletonDependency
{
    private readonly ConcurrentDictionary<int, DateTimeOffset> _lastOpened = new();

    public ApiKeyUsageGate(ApiKeySetting setting)
    {
        Interval = setting.LastUsedWriteInterval;
    }

    public TimeSpan Interval { get; }

    public bool TryOpen(int keyId, DateTimeOffset now)
    {
        if (_lastOpened.TryGetValue(keyId, out var previous)) return now - previous >= Interval && _lastOpened.TryUpdate(keyId, now, previous);

        return _lastOpened.TryAdd(keyId, now);
    }
}
