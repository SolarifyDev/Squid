namespace Squid.Core.Settings.ServerTask;

/// <summary>Tunables of the task progress wait (<c>WaitServerTaskProgressRequest</c>). Code defaults only.</summary>
public class ServerTaskProgressWaitSetting : IConfigurationSetting
{
    public const int DefaultUntilDoneReadGapMilliseconds = 1000;

    /// <summary>The shortest time between two reads of a wait for a task's end, which a busy log wakes several times a second.</summary>
    public int UntilDoneReadGapMilliseconds { get; set; } = DefaultUntilDoneReadGapMilliseconds;

    public const int DefaultOutcomeSettleMilliseconds = 3000;

    /// <summary>How long a wait that sees a task finished keeps reading until the run's definitive outcome line is stored (its task node leaves Running).</summary>
    public int OutcomeSettleMilliseconds { get; set; } = DefaultOutcomeSettleMilliseconds;
}
