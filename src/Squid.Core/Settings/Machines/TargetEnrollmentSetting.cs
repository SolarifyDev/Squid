namespace Squid.Core.Settings.Machines;

/// <summary>Tunables of target enrollment tickets. Code defaults only.</summary>
public class TargetEnrollmentSetting : IConfigurationSetting
{
    public const int DefaultTakeLeaseMinutes = 10;

    /// <summary>
    /// How long a first registration holds a ticket it took. One that never finished (its server stopped mid-way) gives the ticket up after this,
    /// so the installer can run again while the ticket lives.
    /// </summary>
    public TimeSpan TakeLease { get; set; } = TimeSpan.FromMinutes(DefaultTakeLeaseMinutes);
}
