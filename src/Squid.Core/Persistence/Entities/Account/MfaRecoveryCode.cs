namespace Squid.Core.Persistence.Entities.Account;

public class MfaRecoveryCode : IEntity<long>
{
    public long Id { get; set; }

    public int UserAccountId { get; set; }

    public string CodeHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UsedAt { get; set; }
}
