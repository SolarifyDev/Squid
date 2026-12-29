namespace Squid.Core.Persistence.Entities.Account;

public static class TwoFactorPolicyModes
{
    public const string Include = "include";
    public const string Exclude = "exclude";
}

/// <summary>
/// Per-user override for instance two-factor authentication enforcement.
/// Precedence: <see cref="TwoFactorPolicyModes.Exclude"/> (never forced) &gt;
/// <see cref="TwoFactorPolicyModes.Include"/> (always forced) &gt;
/// <see cref="AuthenticationSettings.RequireTwoFactor"/>.
/// </summary>
public class UserTwoFactorPolicy : IEntity, IAuditable
{
    public int UserAccountId { get; set; }

    public string PolicyMode { get; set; }

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
