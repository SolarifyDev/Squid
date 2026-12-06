using Squid.Message.Enums.Idempotency;

namespace Squid.Core.Persistence.Entities.Idempotency;

/// <summary>An <c>Idempotency-Key</c> a caller sent with a command: held while the command runs, then the (secret-masked) response it answered.</summary>
public class IdempotencyRecord : IEntity<long>
{
    public long Id { get; set; }

    public int UserId { get; set; }

    public int ApiKeyId { get; set; }

    public int SpaceId { get; set; }

    public string MessageType { get; set; }

    public string IdempotencyKey { get; set; }

    public string RequestHash { get; set; }

    public IdempotencyRecordStatus Status { get; set; }

    public DateTimeOffset LockedUntil { get; set; }

    public string ResponseType { get; set; }

    public string ResponseJson { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset? CompletedDate { get; set; }
}
