using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Constants;

namespace Squid.Message.Models.Account;

public class MfaEnrollmentSetupDto : IBaseModel
{
    public string FactorType { get; set; }

    [SecretField]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string ManualEntryKey { get; set; }

    [SecretField]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string OtpAuthUri { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Issuer { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string AccountName { get; set; }
}

public class MfaEnrollmentConfirmData : IBaseModel
{
    public string Stage { get; set; } = LoginStages.Authenticated;

    public string FactorType { get; set; }

    [SecretField] public string AccessToken { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public UserAccountDto UserAccount { get; set; }

    [SecretField] public List<string> RecoveryCodes { get; set; } = [];
}

public class MfaStatusDto : IBaseModel
{
    public bool Enabled { get; set; }

    public string FactorType { get; set; }

    public DateTimeOffset? EnabledAt { get; set; }

    public int UnusedRecoveryCodeCount { get; set; }

    public bool RequiredByPolicy { get; set; }
}

public class RotateRecoveryCodesData : IBaseModel
{
    [SecretField] public List<string> RecoveryCodes { get; set; } = [];
}

public class AuthenticationSettingsDto : IBaseModel
{
    public bool RequireTwoFactor { get; set; }

    /// <summary>
    /// Monotonic counter incremented on every authentication policy change (global toggle or per-user overrides);
    /// used for audit correlation and optimistic concurrency via <c>ExpectedPolicyVersion</c> (not an active JWT validation claim).
    /// </summary>
    public long TwoFactorPolicyVersion { get; set; }

    public DateTimeOffset? TwoFactorEnforcedAt { get; set; }

    public bool MasterKeyReady { get; set; }

    public bool CallerMfaEnabled { get; set; }

    public int EnrolledUserCount { get; set; }

    public int TotalInteractiveUserCount { get; set; }

    public List<string> SupportedFactorTypes { get; set; } = [];

    public List<int> IncludedUserIds { get; set; } = [];

    public List<int> ExcludedUserIds { get; set; } = [];
}
