using Squid.Core.Settings.Plans;

namespace Squid.Core.Settings.Secrets;

/// <summary>Tunables of secret slots. Code defaults only.</summary>
public class SecretSlotSetting : IConfigurationSetting
{
    public const int DefaultLifetimeMinutes = 15;

    public const int DefaultMaxPendingPerKey = 20;

    public const int DefaultMaxPendingPerUser = 50;

    public const int DefaultFillWaitSeconds = 10;

    /// <summary>How long a slot can be filled and used, from when it was asked for and again from when it was filled.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(DefaultLifetimeMinutes);

    /// <summary>
    /// How long an expired slot is kept before it is purged with its value: as long as a plan token lives, so a plan that used it can resume.
    /// </summary>
    public TimeSpan PurgeAfterExpiry { get; set; } = TimeSpan.FromMinutes(PlanSetting.DefaultTokenLifetimeMinutes);

    /// <summary>
    /// How many slots one key (or one session) of a person may have waiting to be filled at once; a plan that asks for more is refused.
    /// </summary>
    public int MaxPendingPerKey { get; set; } = DefaultMaxPendingPerKey;

    /// <summary>How many slots one person may have waiting to be filled at once, all their keys and sessions together.</summary>
    public int MaxPendingPerUser { get; set; } = DefaultMaxPendingPerUser;

    /// <summary>How long an MCP retry, after the person said they entered the secrets, waits for the page's save before it asks again.</summary>
    public TimeSpan FillWait { get; set; } = TimeSpan.FromSeconds(DefaultFillWaitSeconds);
}
