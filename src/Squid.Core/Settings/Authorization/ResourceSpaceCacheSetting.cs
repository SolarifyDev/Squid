namespace Squid.Core.Settings.Authorization;

/// <summary>How many resource → space facts each server process keeps in memory for authorization. Code defaults only.</summary>
public class ResourceSpaceCacheSetting : IConfigurationSetting
{
    public const int DefaultCapacity = 100_000;

    /// <summary>The most entries held; when full the cache starts over. A value of zero or less falls back to <see cref="DefaultCapacity"/>.</summary>
    public int Capacity { get; set; } = DefaultCapacity;

    public int EffectiveCapacity => Capacity > 0 ? Capacity : DefaultCapacity;
}
