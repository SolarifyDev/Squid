using Squid.Message.Enums.Account;

namespace Squid.Message.Models.Account;

/// <summary>One key in the system-wide key list: who owns it and what is known about it. Never the key itself or its hash.</summary>
public class ApiKeySummaryDto
{
    public int Id { get; set; }

    public int OwnerUserId { get; set; }

    public string OwnerDisplayName { get; set; }

    public bool OwnerIsServiceAccount { get; set; }

    /// <summary>What the key is for: the description given when it was created.</summary>
    public string Purpose { get; set; }

    public string Hint { get; set; }

    public ApiKeyKind Kind { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public bool IsExpired { get; set; }
}
