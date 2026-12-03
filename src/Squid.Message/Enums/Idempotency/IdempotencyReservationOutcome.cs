namespace Squid.Message.Enums.Idempotency;

/// <summary>What reserving an idempotency key found: the key is now held by this call, or an earlier call with the same key decides the answer.</summary>
public enum IdempotencyReservationOutcome
{
    Acquired,
    Replay,
    Reused,
    InFlight
}
