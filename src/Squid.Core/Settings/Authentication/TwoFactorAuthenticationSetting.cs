using System.Net;

namespace Squid.Core.Settings.Authentication;

/// <summary>
/// Bounded configuration for generic two-factor authentication (<c>Authentication:TwoFactor:*</c>).
/// Standard RFC 6238 TOTP parameters (6 digits, 30s period, SHA-1, +/-1 step skew) are intentionally fixed
/// for cross-authenticator interoperability rather than configurable.
/// </summary>
public class TwoFactorAuthenticationSetting : IConfigurationSetting
{
    public const string DefaultIssuer = "Squid";
    public const int DefaultChallengeLifetimeSeconds = 300;
    public const int MinChallengeLifetimeSeconds = 60;
    public const int MaxChallengeLifetimeSeconds = 900;

    public const int DefaultMaxChallengeAttempts = 5;
    public const int MinMaxChallengeAttempts = 3;
    public const int MaxMaxChallengeAttempts = 10;

    public const int DefaultRecoveryCodeCount = 10;
    public const int MinRecoveryCodeCount = 6;
    public const int MaxRecoveryCodeCount = 20;

    public const int DefaultRateLimitWindowSeconds = 300;
    public const int MinRateLimitWindowSeconds = 60;
    public const int MaxRateLimitWindowSeconds = 3600;

    public const int DefaultRateLimitMaxAccountAttempts = 10;
    public const int MinRateLimitMaxAccountAttempts = 3;
    public const int MaxRateLimitMaxAccountAttempts = 30;

    public const int DefaultRateLimitMaxIpAttempts = 30;
    public const int MinRateLimitMaxIpAttempts = 5;
    public const int MaxRateLimitMaxIpAttempts = 120;

    public const int DefaultRateLimitBlockSeconds = 300;
    public const int MinRateLimitBlockSeconds = 60;
    public const int MaxRateLimitBlockSeconds = 3600;

    public const int MaxIssuerLength = 64;

    public string Issuer { get; set; } = DefaultIssuer;

    public int ChallengeLifetimeSeconds { get; set; } = DefaultChallengeLifetimeSeconds;

    public int MaxChallengeAttempts { get; set; } = DefaultMaxChallengeAttempts;

    public int RecoveryCodeCount { get; set; } = DefaultRecoveryCodeCount;

    public int RateLimitWindowSeconds { get; set; } = DefaultRateLimitWindowSeconds;

    public int RateLimitMaxAccountAttempts { get; set; } = DefaultRateLimitMaxAccountAttempts;

    public int RateLimitMaxIpAttempts { get; set; } = DefaultRateLimitMaxIpAttempts;

    public int RateLimitBlockSeconds { get; set; } = DefaultRateLimitBlockSeconds;

    /// <summary>
    /// When true, toggling global 2FA enforcement ON also forces previously MFA-authenticated sessions
    /// from earlier policy versions to re-authenticate. When false (default), only password-only or
    /// un-enrolled sessions are invalidated immediately, while already MFA-verified sessions stay active.
    /// </summary>
    public bool EnforcePolicyVersionOnSession { get; set; }

    /// <summary>
    /// Registered reverse-proxy IP addresses or CIDRs whose <c>X-Forwarded-For</c> header may be trusted
    /// when computing rate-limit source buckets. Empty by default (always use direct socket <c>RemoteIpAddress</c>).
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];

    public TwoFactorAuthenticationSetting()
    {
    }

    public TwoFactorAuthenticationSetting(IConfiguration configuration)
    {
        if (configuration == null) return;

        var section = configuration.GetSection("Authentication:TwoFactor");

        var configuredIssuer = section.GetValue<string>("Issuer");
        Issuer = string.IsNullOrWhiteSpace(configuredIssuer) ? DefaultIssuer : configuredIssuer.Trim();

        ChallengeLifetimeSeconds = section.GetValue<int?>("ChallengeLifetimeSeconds") ?? DefaultChallengeLifetimeSeconds;
        MaxChallengeAttempts = section.GetValue<int?>("MaxChallengeAttempts") ?? DefaultMaxChallengeAttempts;
        RecoveryCodeCount = section.GetValue<int?>("RecoveryCodeCount") ?? DefaultRecoveryCodeCount;

        var rateLimit = section.GetSection("RateLimit");
        RateLimitWindowSeconds = rateLimit.GetValue<int?>("WindowSeconds") ?? DefaultRateLimitWindowSeconds;
        RateLimitMaxAccountAttempts = rateLimit.GetValue<int?>("MaxAccountAttempts") ?? DefaultRateLimitMaxAccountAttempts;
        RateLimitMaxIpAttempts = rateLimit.GetValue<int?>("MaxIpAttempts") ?? DefaultRateLimitMaxIpAttempts;
        RateLimitBlockSeconds = rateLimit.GetValue<int?>("BlockSeconds") ?? DefaultRateLimitBlockSeconds;

        EnforcePolicyVersionOnSession = section.GetValue<bool?>("EnforcePolicyVersionOnSession") ?? false;
        TrustedProxies = section.GetSection("TrustedProxies").GetChildren()
            .Select(c => c.Value?.Trim())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();

        Validate();
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Issuer) || Issuer.Length > MaxIssuerLength || Issuer.Contains(':'))
            throw new InvalidOperationException($"Authentication:TwoFactor:Issuer must be 1-{MaxIssuerLength} characters and must not contain ':'.");

        EnsureInRange(ChallengeLifetimeSeconds, MinChallengeLifetimeSeconds, MaxChallengeLifetimeSeconds, "Authentication:TwoFactor:ChallengeLifetimeSeconds");
        EnsureInRange(MaxChallengeAttempts, MinMaxChallengeAttempts, MaxMaxChallengeAttempts, "Authentication:TwoFactor:MaxChallengeAttempts");
        EnsureInRange(RecoveryCodeCount, MinRecoveryCodeCount, MaxRecoveryCodeCount, "Authentication:TwoFactor:RecoveryCodeCount");
        EnsureInRange(RateLimitWindowSeconds, MinRateLimitWindowSeconds, MaxRateLimitWindowSeconds, "Authentication:TwoFactor:RateLimit:WindowSeconds");
        EnsureInRange(RateLimitMaxAccountAttempts, MinRateLimitMaxAccountAttempts, MaxRateLimitMaxAccountAttempts, "Authentication:TwoFactor:RateLimit:MaxAccountAttempts");
        EnsureInRange(RateLimitMaxIpAttempts, MinRateLimitMaxIpAttempts, MaxRateLimitMaxIpAttempts, "Authentication:TwoFactor:RateLimit:MaxIpAttempts");
        EnsureInRange(RateLimitBlockSeconds, MinRateLimitBlockSeconds, MaxRateLimitBlockSeconds, "Authentication:TwoFactor:RateLimit:BlockSeconds");

        if (TrustedProxies != null)
        {
            foreach (var entry in TrustedProxies)
            {
                if (string.IsNullOrWhiteSpace(entry) || (!IPAddress.TryParse(entry, out _) && !IPNetwork.TryParse(entry, out _)))
                    throw new InvalidOperationException($"Authentication:TwoFactor:TrustedProxies contains invalid IP or CIDR entry '{entry}'.");
            }
        }
    }

    private static void EnsureInRange(int value, int min, int max, string settingName)
    {
        if (value < min || value > max)
            throw new InvalidOperationException($"{settingName} must be between {min} and {max} (got {value}).");
    }
}
