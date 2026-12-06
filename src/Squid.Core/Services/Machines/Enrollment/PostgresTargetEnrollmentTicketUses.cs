using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Settings.Machines;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary><see cref="ITargetEnrollmentTicketUses"/> as rows of <c>target_enrollment_ticket_use</c>, keyed by the ticket's id, each write on its own connection (as <c>PostgresPackageUploadTicketUses</c>).</summary>
public sealed class PostgresTargetEnrollmentTicketUses(SquidDbContext db, TargetEnrollmentSetting setting) : ITargetEnrollmentTicketUses
{
    // A row nobody holds any more (a take past its lease that never completed, never revoked) is taken over.
    private const string TakeSql = """
        INSERT INTO target_enrollment_ticket_use AS t (ticket_id, space_id, user_id) VALUES ($1, $2, $3)
        ON CONFLICT (ticket_id) DO UPDATE SET created_date = now()
        WHERE t.machine_id IS NULL AND t.revoked_date IS NULL AND t.created_date < now() - $4
        RETURNING ticket_id
        """;

    private const string CompleteSql = "UPDATE target_enrollment_ticket_use SET machine_id = $2, completed_date = now() WHERE ticket_id = $1 AND machine_id IS NULL AND revoked_date IS NULL";

    private const string ReleaseSql = "DELETE FROM target_enrollment_ticket_use WHERE ticket_id = $1 AND machine_id IS NULL AND revoked_date IS NULL";

    private const string FindSql = "SELECT machine_id, revoked_date FROM target_enrollment_ticket_use WHERE ticket_id = $1 AND (machine_id IS NOT NULL OR revoked_date IS NOT NULL OR created_date >= now() - $2)";

    private const string RevokeSql = """
        INSERT INTO target_enrollment_ticket_use AS t (ticket_id, space_id, user_id, revoked_date, revoked_by) VALUES ($1, $2, $3, now(), $3)
        ON CONFLICT (ticket_id) DO UPDATE SET revoked_date = COALESCE(t.revoked_date, now()), revoked_by = COALESCE(t.revoked_by, EXCLUDED.revoked_by)
        WHERE t.space_id = EXCLUDED.space_id
        RETURNING machine_id, revoked_date
        """;

    public async Task<bool> TryTakeAsync(TargetEnrollmentTicketPayload ticket, CancellationToken ct) => await ReadAsync(TakeSql, [ticket.Id, ticket.SpaceId, ticket.UserId, setting.TakeLease], _ => true, ct).ConfigureAwait(false);

    public Task CompleteAsync(TargetEnrollmentTicketPayload ticket, int machineId, CancellationToken ct) => ReadAsync(CompleteSql, [ticket.Id, machineId], _ => true, ct);

    public Task ReleaseAsync(TargetEnrollmentTicketPayload ticket, CancellationToken ct) => ReadAsync(ReleaseSql, [ticket.Id], _ => true, ct);

    public Task<TargetEnrollmentTicketUse> FindAsync(string ticketId, CancellationToken ct) => ReadAsync(FindSql, [ticketId, setting.TakeLease], Use, ct);

    public Task<TargetEnrollmentTicketUse> RevokeAsync(string ticketId, int spaceId, int revokedBy, CancellationToken ct) => ReadAsync(RevokeSql, [ticketId, spaceId, revokedBy], Use, ct);

    private static TargetEnrollmentTicketUse Use(NpgsqlDataReader row) => new(row.IsDBNull(0) ? null : row.GetInt32(0), row.IsDBNull(1) ? null : row.GetFieldValue<DateTimeOffset>(1));

    // The first row read, or default when there is none.
    private async Task<T> ReadAsync<T>(string sql, IEnumerable<object> values, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        return await reader.ReadAsync(ct).ConfigureAwait(false) ? read(reader) : default;
    }
}
