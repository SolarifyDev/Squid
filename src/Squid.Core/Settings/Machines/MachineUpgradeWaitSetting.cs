namespace Squid.Core.Settings.Machines;

/// <summary>Tunables of the wait for an agent upgrade (<c>WaitMachineUpgradeRequest</c>). Code defaults only.</summary>
public class MachineUpgradeWaitSetting : IConfigurationSetting
{
    public const int DefaultReadGapMilliseconds = 500;

    /// <summary>The shortest time between two reads of one upgrade for all who wait for it on this server.</summary>
    public int ReadGapMilliseconds { get; set; } = DefaultReadGapMilliseconds;

    public const int DefaultInServerWaitMinutes = 10;

    /// <summary>The longest one call waits for the in-product assistant, whose calls run in the server and have no HTTP time limit.</summary>
    public int InServerWaitMinutes { get; set; } = DefaultInServerWaitMinutes;

    public const int DefaultMaxSteps = 50;

    /// <summary>The last steps an answer carries.</summary>
    public int MaxSteps { get; set; } = DefaultMaxSteps;
}
