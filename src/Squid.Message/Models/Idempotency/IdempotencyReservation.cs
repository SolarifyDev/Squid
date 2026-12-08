using Squid.Message.Enums.Idempotency;

namespace Squid.Message.Models.Idempotency;

/// <summary>
/// The answer to reserving a key: the record now held (<see cref="IdempotencyReservationOutcome.Acquired"/>, with the lock taken and, when it was
/// taken over from a call presumed dead, the lock that call held), or the stored response of the call that completed with it (<see cref="IdempotencyReservationOutcome.Replay"/>).
/// </summary>
public sealed record IdempotencyReservation(IdempotencyReservationOutcome Outcome, long RecordId = 0, string ResponseType = null, string ResponseJson = null, DateTime? LockedUntil = null, DateTime? TakenOverFrom = null);
