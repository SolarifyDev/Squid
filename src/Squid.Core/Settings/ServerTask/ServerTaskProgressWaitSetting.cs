namespace Squid.Core.Settings.ServerTask;

/// <summary>Tunables of the task progress wait (<c>WaitServerTaskProgressRequest</c>). Code defaults only.</summary>
public class ServerTaskProgressWaitSetting : IConfigurationSetting
{
    public const int DefaultReadGapMilliseconds = 500;

    /// <summary>The shortest time between two reads of one task for all who wait for it on this server: a busy log wakes them several times a second.</summary>
    public int ReadGapMilliseconds { get; set; } = DefaultReadGapMilliseconds;

    public const int DefaultOutcomeSettleMilliseconds = 3000;

    /// <summary>How long a wait that sees a task finished keeps reading until the run's definitive outcome line is stored (its task node leaves Running).</summary>
    public int OutcomeSettleMilliseconds { get; set; } = DefaultOutcomeSettleMilliseconds;
}
