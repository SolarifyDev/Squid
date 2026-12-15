using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>What the worker needs of the settings: whether the assistant is on and how many runs may work at once on this replica.</summary>
public sealed record AssistantWorkerSettings(bool Enabled, int MaxConcurrent);

/// <summary>Keeps what <paramref name="load"/> answered for <see cref="AssistantRunTimings.SettingsCacheTtl"/> (by <paramref name="clock"/>), so an idle replica reads the settings once per interval, not once per poll.</summary>
public sealed class AssistantWorkerSettingsCache(Func<CancellationToken, Task<AssistantWorkerSettings>> load, Func<DateTime> clock)
{
    private AssistantWorkerSettings _value;
    private DateTime _loadedAt;

    public async Task<AssistantWorkerSettings> GetAsync(CancellationToken ct)
    {
        if (_value != null && clock() - _loadedAt < AssistantRunTimings.SettingsCacheTtl) return _value;

        _value = await load(ct).ConfigureAwait(false);
        _loadedAt = clock();

        return _value;
    }

    public static AssistantWorkerSettings From(Squid.Core.Persistence.Entities.Assistant.AssistantModelSettings stored) => new(stored is { Enabled: true }, Math.Max(1, stored?.MaxConcurrentConversations ?? AssistantModelLimits.DefaultMaxConcurrentConversations));
}
