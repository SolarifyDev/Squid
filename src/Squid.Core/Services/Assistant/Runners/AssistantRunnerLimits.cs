namespace Squid.Core.Services.Assistant.Runners;

/// <summary>Every tuning value of the "My computer" engine, in one place. None is read from configuration.</summary>
public static class AssistantRunnerLimits
{
    /// <summary>A pairing code works once, within this long of being made.</summary>
    public const int PairingLifetimeSeconds = 600;

    public static readonly TimeSpan PairingLifetime = TimeSpan.FromSeconds(PairingLifetimeSeconds);

    /// <summary>A runner is online when it was seen within this long (every call it makes is a sign of life).</summary>
    public const int OnlineWindowSeconds = 60;

    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(OnlineWindowSeconds);

    /// <summary>A run queued for a computer that is not online fails with <c>RunnerOffline</c> after this long.</summary>
    public const int OfflineRunTimeoutSeconds = 120;

    public static readonly TimeSpan OfflineRunTimeout = TimeSpan.FromSeconds(OfflineRunTimeoutSeconds);

    /// <summary>How long a runner holds a run without a sign of it. Told to the runner, which heartbeats at least every <see cref="HeartbeatSeconds"/>.</summary>
    public const int LeaseSeconds = 30;

    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(LeaseSeconds);

    public const int HeartbeatSeconds = 10;

    /// <summary>The longest a work request waits for a run (the runner asks for less or the same).</summary>
    public const int MaxWaitSeconds = 25;

    /// <summary>While a work request waits on this replica it looks at the table this often, for a message that was sent on another replica. A message sent on this one wakes it at once.</summary>
    public static readonly TimeSpan WorkPoll = TimeSpan.FromSeconds(3);

    /// <summary>The server's worker looks for local runs whose computer went away this often, and only while a runner exists.</summary>
    public static readonly TimeSpan OfflineSweepInterval = TimeSpan.FromSeconds(10);

    public const int MaxTextBytesPerCall = 64 * 1024;

    public const int MaxTextBytesPerRun = 2 * 1024 * 1024;

    public const int MaxHistoryBytes = 200 * 1024;

    /// <summary>The pairing endpoint is refused after this many wrong codes from one address in <see cref="PairingWindow"/>.</summary>
    /// <summary>
    /// Squid has no forwarded-headers handling, so behind an ingress or a load balancer every caller shares one address: a few typos by one person must not lock everyone out. The address limit is therefore generous, and the overall one is the real guard:
    /// a code has 31^8 (about 8.5 x 10^11) values and lives ten minutes, so <see cref="PairingFailuresOverall"/> wrong guesses in <see cref="PairingWindow"/> leave a guesser no chance.
    /// </summary>
    public const int PairingFailuresPerAddress = 20;

    /// <summary>The same, from every address together.</summary>
    public const int PairingFailuresOverall = 60;

    public static readonly TimeSpan PairingWindow = TimeSpan.FromMinutes(10);

    /// <summary>The most computers one person may have paired and not removed.</summary>
    public const int MaxRunnersPerUser = 20;

    public const int MaxNameLength = 100;

    public const int MaxFieldLength = 64;

    public const int MaxHarnesses = 20;

    public const int MaxErrorMessageLength = 200;

    /// <summary>No look-alikes: no 0/O, 1/I/L.</summary>
    public const string PairingAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public const int PairingCodeLength = 8;
}
