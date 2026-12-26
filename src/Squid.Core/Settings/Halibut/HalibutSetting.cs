namespace Squid.Core.Settings.Halibut;

public class HalibutSetting : IConfigurationSetting
{
    public HalibutSetting() { }

    public HalibutSetting(IConfiguration configuration)
    {
        var section = configuration.GetSection("Halibut");

        Polling = section.GetSection("Polling").Get<PollingSettings>() ?? new PollingSettings();
        Observer = section.GetSection("Observer").Get<ObserverSettings>() ?? new ObserverSettings();
        Liveness = section.GetSection("Liveness").Get<LivenessSettings>() ?? new LivenessSettings();
        CircuitBreaker = section.GetSection("CircuitBreaker").Get<CircuitBreakerSettings>() ?? new CircuitBreakerSettings();
        RpcRetry = section.GetSection("RpcRetry").Get<RpcRetrySettings>() ?? new RpcRetrySettings();
        Trust = section.GetSection("Trust").Get<TrustSettings>() ?? new TrustSettings();
        DataStreamStorage = section.GetSection("DataStreamStorage").Get<DataStreamStorageSettings>() ?? new DataStreamStorageSettings();
        RedisQueue = section.GetSection("RedisQueue").Get<RedisQueueSettings>() ?? new RedisQueueSettings();
        Capabilities = section.GetSection("Capabilities").Get<CapabilitiesSettings>() ?? new CapabilitiesSettings();
    }

    public PollingSettings Polling { get; set; } = new();
    public ObserverSettings Observer { get; set; } = new();
    public LivenessSettings Liveness { get; set; } = new();
    public CircuitBreakerSettings CircuitBreaker { get; set; } = new();
    public RpcRetrySettings RpcRetry { get; set; } = new();
    public TrustSettings Trust { get; set; } = new();
    public DataStreamStorageSettings DataStreamStorage { get; set; } = new();
    public RedisQueueSettings RedisQueue { get; set; } = new();
    public CapabilitiesSettings Capabilities { get; set; } = new();
}

/// <summary>
/// How a dispatch re-reads an agent's advertised capabilities when a call over the version it chose fails (an agent that was
/// downgraded answers a newer-protocol call with a plain transport error). A value of zero or less is invalid and falls back to its default.
/// </summary>
public class CapabilitiesSettings
{
    public const int DefaultRefreshTimeoutSeconds = 10;

    /// <summary>Upper bound on the capabilities call made to decide whether the agent still speaks the protocol version in use.</summary>
    public int RefreshTimeoutSeconds { get; set; } = DefaultRefreshTimeoutSeconds;

    public TimeSpan RefreshTimeout => TimeSpan.FromSeconds(RefreshTimeoutSeconds > 0 ? RefreshTimeoutSeconds : DefaultRefreshTimeoutSeconds);
}

/// <summary>
/// The cross-pod leg of the polling-agent queue: a request goes to Redis only when no live poller of its agent is attached to the pod that issues it.
/// A value of zero or less (or a blank prefix) is invalid and falls back to its default.
/// </summary>
public class RedisQueueSettings
{
    public const string DefaultKeyPrefix = "squid";
    public const int DefaultLivenessWindowSeconds = 15;
    public const int DefaultFailureThreshold = 3;
    public const int DefaultOpenDurationSeconds = 5;
    public const int DefaultProbeIntervalSeconds = 3;
    public const int DefaultProbeTimeoutSeconds = 2;
    public const int DefaultKeyRotationMinutes = 10;
    public const int DefaultReplicaHeartbeatSeconds = 5;
    public const int DefaultApplyResponseBudgetSeconds = 10;

    /// <summary>Prefix of every Redis key the queue writes. Two Squid installations sharing one Redis must use different prefixes.</summary>
    public string KeyPrefix { get; set; } = DefaultKeyPrefix;

    /// <summary>How long after its last sign of life (a dequeue started or ended, a request handed out or answered) a poller still counts as attached to this pod. Must cover the gap while an agent reconnects.</summary>
    public int LivenessWindowSeconds { get; set; } = DefaultLivenessWindowSeconds;

    /// <summary>Consecutive Redis failures before the breaker opens and cross-pod requests fail fast.</summary>
    public int FailureThreshold { get; set; } = DefaultFailureThreshold;

    /// <summary>How long the breaker stays open before the next ping may close it.</summary>
    public int OpenDurationSeconds { get; set; } = DefaultOpenDurationSeconds;

    /// <summary>How often Redis is pinged to detect an outage or its end.</summary>
    public int ProbeIntervalSeconds { get; set; } = DefaultProbeIntervalSeconds;

    /// <summary>A ping slower than this counts as a failure.</summary>
    public int ProbeTimeoutSeconds { get; set; } = DefaultProbeTimeoutSeconds;

    /// <summary>How long one data key seals queued messages before a new one is made. Wrapping a key costs a 600k-iteration PBKDF2, so it is done per period, not per message.</summary>
    public int KeyRotationMinutes { get; set; } = DefaultKeyRotationMinutes;

    /// <summary>How often this replica records in the database that it is alive. Another replica counts as live for three intervals after its last beat. While none is live, no request is ever sent through Redis.</summary>
    public int ReplicaHeartbeatSeconds { get; set; } = DefaultReplicaHeartbeatSeconds;

    /// <summary>How long a response for a request that came from another pod may take to be written to Redis before the agent's connection stops waiting for it (the requesting pod then fails the request as a transient error).</summary>
    public int ApplyResponseBudgetSeconds { get; set; } = DefaultApplyResponseBudgetSeconds;
}

/// <summary>
/// How a server replica keeps its polling-agent trust list converged with the database, so an agent registered (or removed) through one
/// replica is accepted (or rejected) by the others without a restart. A value of zero or less is invalid and falls back to its default.
/// </summary>
public class TrustSettings
{
    public const int DefaultRefreshIntervalSeconds = 15;
    public const int DefaultUnauthorizedRefreshMinIntervalSeconds = 2;

    /// <summary>How often the trust list is re-read from the database.</summary>
    public int RefreshIntervalSeconds { get; set; } = DefaultRefreshIntervalSeconds;

    /// <summary>Minimum gap between refreshes triggered by connections from unknown clients, so unauthenticated traffic cannot drive database load.</summary>
    public int UnauthorizedRefreshMinIntervalSeconds { get; set; } = DefaultUnauthorizedRefreshMinIntervalSeconds;

    public TimeSpan RefreshInterval => TimeSpan.FromSeconds(RefreshIntervalSeconds > 0 ? RefreshIntervalSeconds : DefaultRefreshIntervalSeconds);

    public TimeSpan UnauthorizedRefreshMinInterval => TimeSpan.FromSeconds(UnauthorizedRefreshMinIntervalSeconds > 0 ? UnauthorizedRefreshMinIntervalSeconds : DefaultUnauthorizedRefreshMinIntervalSeconds);
}

/// <summary>
/// Where the data streams of a queued Halibut request wait for the pod that holds the agent's connection (the shared database).
/// A value of zero or less is invalid and falls back to its default; a chunk size above <see cref="MaxChunkBytes"/> is lowered to it.
/// </summary>
public class DataStreamStorageSettings
{
    public const int DefaultChunkBytes = 1024 * 1024;
    public const int MaxChunkBytes = 32 * 1024 * 1024;
    public const int DefaultOrphanTtlMinutes = 60;
    public const int DefaultKeyRotationMinutes = 10;

    /// <summary>Size of one stored chunk. Each chunk is one row and the only buffer a store or a read holds, so memory stays near this size however large the stream is.</summary>
    public int ChunkBytes { get; set; } = DefaultChunkBytes;

    /// <summary>Age after which a stored stream nobody collected (its request was cancelled, timed out or never picked up) is removed. Must outlast the longest request pickup wait.</summary>
    public int OrphanTtlMinutes { get; set; } = DefaultOrphanTtlMinutes;

    /// <summary>How long one data key seals stored streams before a new one is made. Wrapping a key costs a 600k-iteration PBKDF2 on the pod that stores and on the pod that reads, so it is done per period, not per request.</summary>
    public int KeyRotationMinutes { get; set; } = DefaultKeyRotationMinutes;
}

/// <summary>
/// Time budgets for retrying a script RPC (GetStatus / Cancel / Complete) that failed with a transient
/// transport error. A value of zero or less is invalid and falls back to its default.
/// </summary>
public class RpcRetrySettings
{
    public const int DefaultBudgetSeconds = 120;
    public const int DefaultCancelBudgetSeconds = 20;
    public const int DefaultCompleteBudgetSeconds = 30;

    /// <summary>Budget for GetStatus retries (also capped by the script's remaining timeout). It bounds when the last retry may START; a single attempt can still wait up to the polling-queue timeout.</summary>
    public int BudgetSeconds { get; set; } = DefaultBudgetSeconds;

    /// <summary>Hard bound on CancelScript's total time, retries included: an attempt still running when it elapses is abandoned (the Halibut proxy takes no cancellation token), so a cancel to a dead agent stays bounded.</summary>
    public int CancelBudgetSeconds { get; set; } = DefaultCancelBudgetSeconds;

    /// <summary>Best-effort budget for CompleteScript retries; like GetStatus it bounds when the last retry may start, not how long one attempt runs.</summary>
    public int CompleteBudgetSeconds { get; set; } = DefaultCompleteBudgetSeconds;
}

public class PollingSettings
{
    public int Port { get; set; } = 10943;
    public bool Enabled { get; set; }
    public int ScriptTimeoutMinutes { get; set; } = 30;
}

public class ObserverSettings
{
    /// <summary>Initial poll interval for GetStatus.</summary>
    public int InitialPollIntervalMs { get; set; } = 1000;

    /// <summary>Upper bound for poll interval after backoff.</summary>
    public int MaxPollIntervalMs { get; set; } = 10_000;

    /// <summary>Multiplier applied per poll for backoff.</summary>
    public double PollBackoffFactor { get; set; } = 1.5;

    /// <summary>How long an agent that can may hold a status call until the script has something new.</summary>
    public int StatusWaitMs { get; set; } = 15_000;

    /// <summary>Pause between two such calls, so a script that prints without end is asked a few times a second at most.</summary>
    public int StatusWaitGapMs { get; set; } = 250;

    /// <summary>Hard cap on in-memory log buffer (script-level) before truncation.</summary>
    public int MaxLogEntries { get; set; } = 100_000;
}

public class LivenessSettings
{
    /// <summary>How often to probe agent liveness during script execution.</summary>
    public int ProbeIntervalSeconds { get; set; } = 5;

    /// <summary>Per-probe timeout. Should be well under ProbeIntervalSeconds.</summary>
    public int ProbeTimeoutSeconds { get; set; } = 3;

    /// <summary>Consecutive failed probes that mark an agent unreachable; one answer starts the count again. By default that is about 80 s without an answer (a probe of an agent that has gone lasts its whole timeout), so that a restart or a short break of the network does not pause a deployment. A status call then under way may have to end first.</summary>
    public int FailureThreshold { get; set; } = 10;
}

public class CircuitBreakerSettings
{
    /// <summary>Consecutive transport failures before the breaker opens for a machine.</summary>
    public int FailureThreshold { get; set; } = 3;

    /// <summary>Seconds the breaker stays open (fail-fast) before allowing a probe.</summary>
    public int OpenDurationSeconds { get; set; } = 60;
}
