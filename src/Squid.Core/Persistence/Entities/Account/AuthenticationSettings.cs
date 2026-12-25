namespace Squid.Core.Persistence.Entities.Account;

/// <summary>
/// Instance-wide interactive authentication policy (singleton row with <see cref="SingletonId"/> = 1).
/// A missing row means default policy: two-factor authentication is optional rather than required for all interactive users.
/// </summary>
public class AuthenticationSettings : IEntity<int>, IAuditable
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public bool RequireTwoFactor { get; set; }

    /// <summary>
    /// Monotonic policy-enable generation counter incremented on each <c>false -&gt; true</c> transition;
    /// used for audit correlation and EF Core optimistic concurrency (not an active JWT enforcement claim).
    /// </summary>
    public long TwoFactorPolicyVersion { get; set; }

    public DateTimeOffset? TwoFactorEnforcedAt { get; set; }

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
