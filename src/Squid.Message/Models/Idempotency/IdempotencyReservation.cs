using Squid.Message.Enums.Idempotency;

namespace Squid.Message.Models.Idempotency;

/// <summary>The answer to reserving a key: the record now held (<see cref="IdempotencyReservationOutcome.Acquired"/>), or the stored response of the call that completed with it (<see cref="IdempotencyReservationOutcome.Replay"/>).</summary>
public sealed record IdempotencyReservation(IdempotencyReservationOutcome Outcome, long RecordId = 0, string ResponseType = null, string ResponseJson = null);
