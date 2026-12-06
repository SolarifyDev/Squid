namespace Squid.Core.Settings.ServerTask;

/// <summary>Tunables of the task progress wait (<c>WaitServerTaskProgressRequest</c>). Code defaults only.</summary>
public class ServerTaskProgressWaitSetting : IConfigurationSetting
{
    public const int DefaultPollIntervalMilliseconds = 1000;

    /// <summary>How often a waiting call reads the task and its log again. Each read is a short query; no connection is held in between.</summary>
    public int PollIntervalMilliseconds { get; set; } = DefaultPollIntervalMilliseconds;

    public const int DefaultOutcomeSettleMilliseconds = 3000;

    /// <summary>How long a wait that sees a task finished keeps reading until the run's definitive outcome line is stored (its task node leaves Running).</summary>
    public int OutcomeSettleMilliseconds { get; set; } = DefaultOutcomeSettleMilliseconds;
}
