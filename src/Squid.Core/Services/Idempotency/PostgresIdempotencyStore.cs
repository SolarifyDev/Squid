using Npgsql;
using Squid.Core.Persistence.Entities.Idempotency;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Models.Idempotency;

namespace Squid.Core.Services.Idempotency;

/// <inheritdoc cref="IIdempotencyStore"/>
public sealed class PostgresIdempotencyStore(SquidDbContext db) : IIdempotencyStore
{
    private const string InsertSql = """
        INSERT INTO idempotency_record (user_id, api_key_id, space_id, message_type, idempotency_key, request_hash, status, locked_until, created_date)
        VALUES ($1, $2, $3, $4, $5, $6, $7, now() + $8, now())
        ON CONFLICT ON CONSTRAINT ux_idempotency_record_scope DO NOTHING
        RETURNING id, locked_until
        """;

    private const string FindSql = """
        SELECT id, request_hash, status, locked_until, locked_until > now(), response_type, response_json::text
        FROM idempotency_record
        WHERE user_id = $1 AND api_key_id = $2 AND space_id = $3 AND message_type = $4 AND idempotency_key = $5
        """;

    private const string TakeOverSql = "UPDATE idempotency_record SET locked_until = now() + $3 WHERE id = $1 AND status = $4 AND locked_until = $2 RETURNING id, locked_until";

    // Both only while the record still holds this call's lock: a call that ran past its lock and was taken over must not undo its successor.
    private const string ReleaseSql = "DELETE FROM idempotency_record WHERE id = $1 AND status = $2 AND locked_until = $3";

    private const string GiveBackSql = "UPDATE idempotency_record SET locked_until = $4 WHERE id = $1 AND status = $2 AND locked_until = $3";

    private const string PurgeSql = "DELETE FROM idempotency_record WHERE created_date < now() - $1";

    // A reservation found and then released before it could be read is retried; past this, the key is reported in flight.
    private const int ReserveAttempts = 3;

    private static readonly short InProgress = (short)IdempotencyRecordStatus.InProgress;

    public async Task<IdempotencyReservation> ReserveAsync(IdempotencyClaim claim, TimeSpan lockTimeout, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        for (var attempt = 0; attempt < ReserveAttempts; attempt++)
        {
            var reservation = await TryReserveAsync(connection, claim, lockTimeout, ct).ConfigureAwait(false);

            if (reservation != null) return reservation;
        }

        return new IdempotencyReservation(IdempotencyReservationOutcome.InFlight);
    }

    public void Complete(long recordId, string responseType, string responseJson)
    {
        var record = new IdempotencyRecord { Id = recordId, Status = IdempotencyRecordStatus.Completed, ResponseType = responseType, ResponseJson = responseJson, CompletedDate = DateTimeOffset.UtcNow };
        var entry = db.Attach(record);

        entry.Property(r => r.Status).IsModified = true;
        entry.Property(r => r.ResponseType).IsModified = true;
        entry.Property(r => r.ResponseJson).IsModified = true;
        entry.Property(r => r.CompletedDate).IsModified = true;

        db.ShouldSaveChanges = true;
    }

    // A record this call took over goes back to the call it took it from, which may still be running past its lock and complete it.
    public async Task ReleaseAsync(IdempotencyTicket ticket, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = ticket.TakenOverFrom is { } previous ? Command(connection, GiveBackSql, ticket.RecordId, InProgress, ticket.LockedUntil, previous) : Command(connection, ReleaseSql, ticket.RecordId, InProgress, ticket.LockedUntil);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> PurgeAsync(TimeSpan retention, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, PurgeSql, retention);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // Null when the record was released between the insert and the read.
    private static async Task<IdempotencyReservation> TryReserveAsync(NpgsqlConnection connection, IdempotencyClaim claim, TimeSpan lockTimeout, CancellationToken ct)
    {
        if (await InsertAsync(connection, claim, lockTimeout, ct).ConfigureAwait(false) is { } inserted) return new IdempotencyReservation(IdempotencyReservationOutcome.Acquired, inserted.Id, LockedUntil: inserted.LockedUntil);

        var existing = await FindAsync(connection, claim, ct).ConfigureAwait(false);

        if (existing == null) return null;

        return await DecideAsync(connection, claim, existing, lockTimeout, ct).ConfigureAwait(false);
    }

    private static async Task<IdempotencyReservation> DecideAsync(NpgsqlConnection connection, IdempotencyClaim claim, ExistingRecord existing, TimeSpan lockTimeout, CancellationToken ct)
    {
        if (existing.RequestHash != claim.RequestHash) return new IdempotencyReservation(IdempotencyReservationOutcome.Reused, existing.Id);

        if (existing.Status == IdempotencyRecordStatus.Completed) return new IdempotencyReservation(IdempotencyReservationOutcome.Replay, existing.Id, existing.ResponseType, existing.ResponseJson);

        if (existing.Locked) return new IdempotencyReservation(IdempotencyReservationOutcome.InFlight, existing.Id);

        var tookOver = await TakeOverAsync(connection, existing, lockTimeout, ct).ConfigureAwait(false);

        return tookOver is { } taken ? new IdempotencyReservation(IdempotencyReservationOutcome.Acquired, existing.Id, LockedUntil: taken.LockedUntil, TakenOverFrom: existing.LockedUntil) : new IdempotencyReservation(IdempotencyReservationOutcome.InFlight, existing.Id);
    }

    private static async Task<HeldLock> InsertAsync(NpgsqlConnection connection, IdempotencyClaim claim, TimeSpan lockTimeout, CancellationToken ct)
    {
        await using var command = Command(connection, InsertSql, claim.UserId, claim.ApiKeyId, claim.SpaceId, claim.MessageType, claim.Key, claim.RequestHash, InProgress, lockTimeout);

        return await ReadLockAsync(command, ct).ConfigureAwait(false);
    }

    private static async Task<HeldLock> ReadLockAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new HeldLock(reader.GetInt64(0), reader.GetFieldValue<DateTime>(1)) : null;
    }

    private static async Task<ExistingRecord> FindAsync(NpgsqlConnection connection, IdempotencyClaim claim, CancellationToken ct)
    {
        await using var command = Command(connection, FindSql, claim.UserId, claim.ApiKeyId, claim.SpaceId, claim.MessageType, claim.Key);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;

        return new ExistingRecord(reader.GetInt64(0), reader.GetString(1), (IdempotencyRecordStatus)reader.GetInt16(2), reader.GetFieldValue<DateTime>(3), reader.GetBoolean(4), NullableString(reader, 5), NullableString(reader, 6));
    }

    // Compare-and-set on the expired lock: of several retries finding the same dead reservation, exactly one takes it over.
    private static async Task<HeldLock> TakeOverAsync(NpgsqlConnection connection, ExistingRecord existing, TimeSpan lockTimeout, CancellationToken ct)
    {
        await using var command = Command(connection, TakeOverSql, existing.Id, existing.LockedUntil, lockTimeout, InProgress);

        return await ReadLockAsync(command, ct).ConfigureAwait(false);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });

        return command;
    }

    private static string NullableString(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private sealed record HeldLock(long Id, DateTime LockedUntil);

    private sealed record ExistingRecord(long Id, string RequestHash, IdempotencyRecordStatus Status, DateTime LockedUntil, bool Locked, string ResponseType, string ResponseJson);
}
