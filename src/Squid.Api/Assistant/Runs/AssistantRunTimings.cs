namespace Squid.Api.Assistant.Runs;

/// <summary>How long a worker holds a run and how often it says so. A worker that stops renewing loses the run to another after <see cref="Lease"/>, so a crashed pod's run is taken over within about that time. The heartbeat is also how a cancel reaches a running run, so it is short.</summary>
public static class AssistantRunTimings
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(2);

    /// <summary>How often an idle worker looks for a run to claim.</summary>
    public static readonly TimeSpan ClaimPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a worker waits after its own failure (the database is down, say) before trying again.</summary>
    public static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(3);

    /// <summary>The text of a model's answer reaches the stream in pieces of at least this many characters, or at least <see cref="TextFlushInterval"/> apart, so a stream of tiny deltas is not a transaction each.</summary>
    public const int TextFlushChars = 400;

    public static readonly TimeSpan TextFlushInterval = TimeSpan.FromMilliseconds(200);
}
