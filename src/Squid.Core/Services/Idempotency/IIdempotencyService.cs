using Squid.Message.Models.Idempotency;

namespace Squid.Core.Services.Idempotency;

/// <summary>
/// Honours the <c>Idempotency-Key</c> a caller sent with a submitted command: the first call with a key runs and its response is kept; a retry with
/// the same key and the same request answers that response again without running; the same key with a different request is refused.
/// </summary>
public interface IIdempotencyService : IScopedDependency
{
    /// <summary>
    /// Reserves the caller's key for <paramref name="command"/>. Null when there is nothing to honour (no key sent, or no signed-in caller to scope
    /// it by). Throws <see cref="Exceptions.IdempotentReplayException"/> when the request already completed with the key,
    /// <see cref="Exceptions.IdempotencyKeyReusedException"/> when the key was used for a different request, and
    /// <see cref="Exceptions.IdempotentRequestInFlightException"/> when a call with the key is still running.
    /// </summary>
    Task<IdempotencyTicket> BeginAsync(object command, CancellationToken ct);

    /// <summary>Records <paramref name="response"/> (secrets left out) against the ticket and saves it together with the command's own writes.</summary>
    Task CompleteAsync(IdempotencyTicket ticket, object response, CancellationToken ct);

    /// <summary>Gives the key back after the command failed, so a retry runs it again. Never throws: the command's own failure is what the caller hears.</summary>
    Task AbandonAsync(IdempotencyTicket ticket);

    /// <summary>Deletes the records older than the retention period; answers how many.</summary>
    Task<int> PurgeAsync(CancellationToken ct);
}
