using Squid.Message.Enums.Account;

namespace Squid.Message.Models.Account;

/// <summary>
/// What an authenticated API key resolves to: its owner plus the facts about the key itself that must be re-checked on every request,
/// so a cached entry can still be rejected once the key expires.
/// </summary>
public class ApiKeyIdentityDto
{
    public int KeyId { get; set; }

    public string KeyHint { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public ApiKeyKind Kind { get; set; }

    public UserAccountDto User { get; set; }
}
