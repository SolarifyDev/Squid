using Squid.Core.Services.Assistant.Settings;

namespace Squid.Api.Assistant.Runs;

/// <summary>What the worker needs of the settings: whether the built-in assistant is on, how many runs may work at once on this replica, and whether "My computer" has anything for it to look after (a computer that was not revoked, or a local run that has not ended: whatever the switch says), and whether the switch allows it.</summary>
public sealed record AssistantWorkerSettings(bool Enabled, int MaxConcurrent, bool LocalWork = false, bool AllowLocalEngines = true);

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

    public static AssistantWorkerSettings From(AssistantModelStatus stored, bool localWork = false) => new(stored is { Enabled: true }, Math.Max(1, stored?.MaxConcurrent ?? AssistantModelOptionCatalog.DefaultMaxConcurrentRuns), localWork, stored?.AllowLocalEngines != false);
}
