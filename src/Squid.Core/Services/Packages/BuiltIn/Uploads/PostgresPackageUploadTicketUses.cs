using Npgsql;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// <see cref="IPackageUploadTicketUses"/> as rows of <c>idempotency_record</c> under the message type <see cref="MessageType"/>, keyed by the
/// ticket's id: in progress while an upload stores the file, completed once it did. Its unique scope (user, API key, space, message type, key)
/// makes taking atomic, and since a ticket binds its user, key and space, one id always lands on one row. The table's purge forgets a ticket
/// after the idempotency retention (24 hours), long after the ticket's own lifetime has ended, so a forgotten ticket is never accepted again.
/// No new table, column or migration (as <c>PostgresAppliedPlans</c>).
/// </summary>
public sealed class PostgresPackageUploadTicketUses(SquidDbContext db) : IPackageUploadTicketUses
{
    /// <summary>Not a CLR type name (those never hold ':'), so it cannot share a row with a command's own key.</summary>
    public const string MessageType = "squid:package-upload-ticket";

    private const string Scope = "user_id = $1 AND api_key_id = $2 AND space_id = $3 AND message_type = $4 AND idempotency_key = $5";

    // The row's lock is the ticket's expiry: nothing takes a ticket over, and a ticket whose upload died is used up (ask for a new one).
    private const string TakeSql = """
        INSERT INTO idempotency_record (user_id, api_key_id, space_id, message_type, idempotency_key, request_hash, status, locked_until, created_date)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, now())
        ON CONFLICT ON CONSTRAINT ux_idempotency_record_scope DO NOTHING
        RETURNING id
        """;

    private const string FinishSql = $"UPDATE idempotency_record SET status = $6, completed_date = now() WHERE {Scope}";

    private const string ReleaseSql = $"DELETE FROM idempotency_record WHERE {Scope} AND status = $6";

    private static readonly short InProgress = (short)IdempotencyRecordStatus.InProgress;

    private static readonly short Completed = (short)IdempotencyRecordStatus.Completed;

    public async Task<bool> TryTakeAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => await ScalarAsync(TakeSql, Key(ticket).Append(ticket.Sha256).Append(InProgress).Append(DateTimeOffset.FromUnixTimeSeconds(ticket.ExpiresAt).UtcDateTime), ct).ConfigureAwait(false) != null;

    public Task FinishAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => ScalarAsync(FinishSql, Key(ticket).Append(Completed), ct);

    public Task ReleaseAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => ScalarAsync(ReleaseSql, Key(ticket).Append(InProgress), ct);

    private static IEnumerable<object> Key(PackageUploadTicketPayload ticket) => [ticket.UserId, ticket.ApiKeyId ?? 0, ticket.SpaceId, MessageType, ticket.Id];

    private async Task<object> ScalarAsync(string sql, IEnumerable<object> values, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }
}
