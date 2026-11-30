namespace Squid.Core.Settings.ApiKeys;

/// <summary>Tunables of API-key authentication. Code defaults only.</summary>
public class ApiKeySetting : IConfigurationSetting
{
    public const int DefaultLastUsedWriteIntervalMinutes = 60;

    /// <summary>How often, at most, a key's <c>last_used_at</c> is written; requests in between only read the cache.</summary>
    public TimeSpan LastUsedWriteInterval { get; set; } = TimeSpan.FromMinutes(DefaultLastUsedWriteIntervalMinutes);
}
