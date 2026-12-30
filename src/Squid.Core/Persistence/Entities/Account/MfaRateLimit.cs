namespace Squid.Core.Persistence.Entities.Account;

public class MfaRateLimit : IEntity
{
    public string Scope { get; set; }

    public string SubjectHash { get; set; }

    public DateTimeOffset WindowStartedAt { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset? BlockedUntil { get; set; }

    public int ConsecutiveBlocks { get; set; }
}
