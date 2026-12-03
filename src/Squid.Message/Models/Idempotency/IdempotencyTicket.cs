namespace Squid.Message.Models.Idempotency;

/// <summary>
/// The record a submitted command holds while it runs: completed with its response, or released when it fails. <c>LockedUntil</c> is the lock
/// it holds, and <c>TakenOverFrom</c> the lock of the call it took the record over from (null when it created the record): releasing gives the
/// record back to that call rather than deleting it, which may still be running past its lock and complete it.
/// </summary>
public sealed record IdempotencyTicket(long RecordId, DateTime? LockedUntil = null, DateTime? TakenOverFrom = null);
