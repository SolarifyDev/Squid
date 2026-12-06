namespace Squid.Core.Settings.Plans;

/// <summary>Tunables of plans. Code defaults only.</summary>
public class PlanSetting : IConfigurationSetting
{
    public const int DefaultTokenLifetimeMinutes = 15;

    /// <summary>How long a plan token can be applied, whatever its risk.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromMinutes(DefaultTokenLifetimeMinutes);
}
