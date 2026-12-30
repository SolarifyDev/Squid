namespace Squid.Core.Persistence.Entities.Account;

public class MfaAuthChallenge : IEntity<Guid>
{
    public Guid Id { get; set; }

    public int UserAccountId { get; set; }

    public string TokenHash { get; set; }

    public string Purpose { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public int FailedAttempts { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
