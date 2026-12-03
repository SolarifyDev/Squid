using Squid.Message.Models.Idempotency;

namespace Squid.Core.Services.Idempotency;

/// <summary>
/// The <c>idempotency_record</c> table. Reserving, releasing and purging each run on a connection of their own and commit at once, so a
/// concurrent duplicate sees a reservation before the command finishes and a failed command never keeps its key. Completing is tracked on the
/// scope's unit of work instead, so it commits in the same save as the command's own writes.
/// </summary>
public interface IIdempotencyStore : IScopedDependency
{
    /// <summary>Takes the key for <paramref name="claim"/> for <paramref name="lockTimeout"/>, or reports the earlier call that holds or completed it. A reservation whose lock expired (its call died) is taken over.</summary>
    Task<IdempotencyReservation> ReserveAsync(IdempotencyClaim claim, TimeSpan lockTimeout, CancellationToken ct);

    /// <summary>Marks the record completed with the (already masked) response, on the scope's unit of work: it is written by the next save.</summary>
    void Complete(long recordId, string responseType, string responseJson);

    /// <summary>
    /// Lets go of a record still in progress that <paramref name="ticket"/> holds, so a retry runs the command again: deletes it, or gives it back
    /// to the call it was taken over from. Does nothing once another call took the record over from this one.
    /// </summary>
    Task ReleaseAsync(IdempotencyTicket ticket, CancellationToken ct);

    /// <summary>Deletes every record created more than <paramref name="retention"/> ago; answers how many.</summary>
    Task<int> PurgeAsync(TimeSpan retention, CancellationToken ct);
}
