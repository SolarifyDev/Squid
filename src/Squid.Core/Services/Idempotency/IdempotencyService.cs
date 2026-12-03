using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Settings.Idempotency;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Models.Idempotency;

namespace Squid.Core.Services.Idempotency;

/// <inheritdoc cref="IIdempotencyService"/>
public sealed class IdempotencyService(IAgentCallContext callContext, IdempotencyClaims claims, IIdempotencyStore store, IUnitOfWork unitOfWork, IdempotencySetting setting) : IIdempotencyService
{
    public async Task<IdempotencyTicket> BeginAsync(object command, CancellationToken ct)
    {
        if (callContext.CredentialsFor(command)?.IdempotencyKey is not { } key) return null;

        EnsureValidKey(key);

        if (claims.For(command, key) is not { } claim) return null;

        var reservation = await store.ReserveAsync(claim, setting.LockTimeout, ct).ConfigureAwait(false);

        return Admit(command, claim, reservation);
    }

    // Saved here rather than by the unit-of-work step around this one: a failed save then reaches AbandonAsync and gives the key back. Saved
    // whatever the call's token says: the handler already returned, so a client that disconnects now must not cost it its key.
    public async Task CompleteAsync(IdempotencyTicket ticket, object response, CancellationToken ct)
    {
        store.Complete(ticket.RecordId, IdempotencyJson.TypeName(response?.GetType()), IdempotencyJson.SerializeResponse(response));

        await unitOfWork.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        unitOfWork.ShouldSaveChanges = false;
    }

    public async Task AbandonAsync(IdempotencyTicket ticket)
    {
        try
        {
            await store.ReleaseAsync(ticket, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not release idempotency record {RecordId}; a retry with its key is refused as in progress until its lock expires", ticket.RecordId);
        }
    }

    public Task<int> PurgeAsync(CancellationToken ct) => store.PurgeAsync(setting.Retention, ct);

    private static void EnsureValidKey(string key)
    {
        if (!IdempotencyHeaders.IsValidKey(key))
            throw new IdempotencyKeyInvalidException();
    }

    private IdempotencyTicket Admit(object command, IdempotencyClaim claim, IdempotencyReservation reservation) => reservation.Outcome switch
    {
        IdempotencyReservationOutcome.Acquired => new IdempotencyTicket(reservation.RecordId, reservation.LockedUntil, reservation.TakenOverFrom),
        IdempotencyReservationOutcome.Replay => throw Replay(command, reservation),
        IdempotencyReservationOutcome.Reused => throw new IdempotencyKeyReusedException(claim.MessageType),
        _ => throw new IdempotentRequestInFlightException(claim.MessageType)
    };

    private IdempotentReplayException Replay(object command, IdempotencyReservation reservation)
    {
        callContext.MarkReplayed(command);

        return new IdempotentReplayException(IdempotencyJson.DeserializeResponse(reservation.ResponseJson, IdempotencyJson.ResolveType(reservation.ResponseType)));
    }
}
