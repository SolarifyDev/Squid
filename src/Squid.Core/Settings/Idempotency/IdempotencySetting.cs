namespace Squid.Core.Settings.Idempotency;

/// <summary>Tunables of the <c>Idempotency-Key</c> header. Code defaults only.</summary>
public class IdempotencySetting : IConfigurationSetting
{
    public const int DefaultRetentionHours = 24;

    public const int DefaultLockTimeoutMinutes = 5;

    /// <summary>How long a key is remembered; after that, a request with the same key is a new request.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromHours(DefaultRetentionHours);

    /// <summary>How long a call holds its key before a retry may take it over (the first call is presumed to have died).</summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromMinutes(DefaultLockTimeoutMinutes);
}
