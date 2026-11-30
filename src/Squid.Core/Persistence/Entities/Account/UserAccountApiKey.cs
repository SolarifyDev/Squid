using Squid.Message.Enums.Account;

namespace Squid.Core.Persistence.Entities.Account;

public class UserAccountApiKey : IEntity<int>, IAuditable
{
    public int Id { get; set; }

    public int UserAccountId { get; set; }

    /// <summary>
    /// The plaintext key for rows from before hashing and for bootstrap keys; a non-presentable placeholder for user keys created since.
    /// Kept populated so replicas still running the plaintext lookup keep working during a rolling upgrade or rollback.
    /// </summary>
    public string ApiKey { get; set; }

    public string? Description { get; set; }

    public bool IsDisabled { get; set; }

    /// <summary>Lowercase hex SHA-256 of the raw key; what authentication looks up.</summary>
    public string? KeyHash { get; set; }

    public string? KeyHint { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public ApiKeyKind Kind { get; set; } = ApiKeyKind.User;

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
