using Npgsql;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// <see cref="IPackageUploadTicketUses"/> and <see cref="IPackageUploadTicketRecords"/> as rows of <c>package_upload_ticket</c>, keyed by the
/// ticket's id. Taking is one atomic upsert (a ticket issued before the table existed has no row yet: taking writes it), so two uploads cannot both
/// take a ticket. Every write commits at once on a connection of its own (as <c>PostgresAppliedPlans</c>), outside the request's unit of work. A
/// row is purged a day after its ticket expired, when a new ticket is issued; an expired ticket is refused by its signature check before any row is
/// read, so a forgotten one is never accepted again. An upload still marked running well past its ticket's expiry
/// (<see cref="PackageUploadStatusSetting.InterruptedAfterExpiryMinutes"/>) died with its server: its status reads it as interrupted.
/// </summary>
public sealed class PostgresPackageUploadTickets(SquidDbContext db, PackageUploadStatusSetting setting, TimeProvider time = null) : IPackageUploadTicketUses, IPackageUploadTicketRecords
{
    /// <summary>
    /// Where the previous release kept single use: <c>idempotency_record</c> rows of this message type, keyed by the ticket's id. For one release
    /// a ticket found there is refused as used, so an upload that release stored (or is storing) cannot be stored again here; remove afterwards.
    /// </summary>
    public const string LegacyUsesMessageType = "squid:package-upload-ticket";

    public const string InterruptedError = "The upload was interrupted before the whole file was stored (the server stopped); nothing was stored. Ask for a new upload link.";

    /// <summary>How long a row outlives its ticket, so its status can still be read after it expired.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    private const string Columns = "id, user_id, api_key_id, space_id, package_id, requested_version, mode, state, is_uploading, size_bytes, sha256, expires_at";

    private const string Values = "$1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12";

    // As Values, typed: an INSERT … SELECT cannot take its parameters' types from the columns.
    private const string TypedValues = "$1::varchar, $2::int, $3::int, $4::int, $5::varchar, $6::text, $7::smallint, $8::smallint, $9::boolean, $10::bigint, $11::char(64), $12::timestamptz";

    private const string Owner = "id = $1 AND user_id = $2 AND space_id = $3";

    private const string RecordSql = $"INSERT INTO package_upload_ticket ({Columns}) VALUES ({Values}) ON CONFLICT (id) DO NOTHING";

    private const string PurgeSql = "DELETE FROM package_upload_ticket WHERE expires_at < $1";

    // The row's lock is the ticket's expiry: nothing takes a ticket over, and a ticket whose upload died is used up (ask for a new one).
    // A ticket with no row yet (issued before the table existed) gets one, unless the previous release's single-use row already holds it.
    private static readonly string TakeSql = $"""
        INSERT INTO package_upload_ticket ({Columns}, upload_started_at)
        SELECT {TypedValues}, now()
        WHERE NOT EXISTS (SELECT 1 FROM idempotency_record WHERE message_type = '{LegacyUsesMessageType}' AND idempotency_key = $1)
        ON CONFLICT (id) DO UPDATE SET is_uploading = true, upload_started_at = now()
        WHERE package_upload_ticket.state <> {Uploaded} AND NOT package_upload_ticket.is_uploading AND package_upload_ticket.user_id = EXCLUDED.user_id AND package_upload_ticket.space_id = EXCLUDED.space_id
        RETURNING id
        """;

    private static readonly string FinishSql = $"UPDATE package_upload_ticket SET state = {Uploaded}, is_uploading = false, version = $4, size_bytes = $5, sha256 = $6, error = NULL, uploaded_date = now() WHERE {Owner}";

    private static readonly string ReleaseSql = $"UPDATE package_upload_ticket SET state = {Failed}, is_uploading = false, error = $4 WHERE {Owner} AND is_uploading AND state <> {Uploaded}";

    private static readonly string RefuseSql = $"UPDATE package_upload_ticket SET state = {Failed}, error = $4 WHERE {Owner} AND NOT is_uploading AND state <> {Uploaded}";

    private const string GetSql = "SELECT id, space_id, package_id, requested_version, mode, state, is_uploading, version, size_bytes, sha256, error, expires_at, uploaded_date, upload_started_at FROM package_upload_ticket WHERE id = $1 AND user_id = $2";

    private const short Uploaded = (short)PackageUploadTicketState.Uploaded;

    private const short Failed = (short)PackageUploadTicketState.Failed;

    public async Task RecordIssuedAsync(PackageUploadTicketPayload ticket, CancellationToken ct)
    {
        await ExecuteAsync(PurgeSql, [Now().Subtract(Retention).UtcDateTime], ct).ConfigureAwait(false);
        await ExecuteAsync(RecordSql, Row(ticket, uploading: false), ct).ConfigureAwait(false);
    }

    public async Task<bool> TryTakeAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => await ScalarAsync(TakeSql, Row(ticket, uploading: true), ct).ConfigureAwait(false) != null;

    public Task FinishAsync(PackageUploadTicketPayload ticket, BuiltInPackageVersionDto stored, CancellationToken ct) => ExecuteAsync(FinishSql, [..Key(ticket), stored?.Version, stored?.SizeBytes, stored?.Sha256], ct);

    public Task ReleaseAsync(PackageUploadTicketPayload ticket, string error, CancellationToken ct) => ExecuteAsync(ReleaseSql, [..Key(ticket), error], ct);

    public Task RecordRefusalAsync(PackageUploadTicketPayload ticket, string error, CancellationToken ct) => ExecuteAsync(RefuseSql, [..Key(ticket), error], ct);

    public async Task<PackageUploadTicketStatusDto> GetAsync(string ticketId, int userId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, GetSql, [ticketId ?? string.Empty, userId]);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Status(reader) : null;
    }

    private PackageUploadTicketStatusDto Status(NpgsqlDataReader reader)
    {
        var state = (PackageUploadTicketState)reader.GetInt16(5);
        var uploading = reader.GetBoolean(6);
        var expiresAt = new DateTimeOffset(reader.GetDateTime(11), TimeSpan.Zero);
        var status = new PackageUploadTicketStatusDto
        {
            TicketId = reader.GetString(0),
            SpaceId = reader.GetInt32(1),
            PackageId = reader.GetString(2),
            Mode = (PackageUploadMode)reader.GetInt16(4),
            State = state,
            IsUploading = uploading,
            Version = Text(reader, 7) ?? Text(reader, 3),
            SizeBytes = reader.IsDBNull(8) ? null : reader.GetInt64(8),
            Sha256 = Text(reader, 9)?.Trim(),
            Error = Text(reader, 10),
            ExpiresAt = expiresAt,
            IsExpired = state != PackageUploadTicketState.Uploaded && !uploading && expiresAt <= Now(),
            UploadedDate = reader.IsDBNull(12) ? null : new DateTimeOffset(reader.GetDateTime(12), TimeSpan.Zero),
            UploadStartedDate = reader.IsDBNull(13) ? null : new DateTimeOffset(reader.GetDateTime(13), TimeSpan.Zero)
        };

        return IsInterrupted(status) ? Interrupted(status) : status;
    }

    // Still marked running well past the ticket's expiry: its server died mid-upload and nothing will clear the mark.
    private bool IsInterrupted(PackageUploadTicketStatusDto status) => status.IsUploading && Now() > status.ExpiresAt.AddMinutes(setting.InterruptedAfterExpiryMinutes);

    private static PackageUploadTicketStatusDto Interrupted(PackageUploadTicketStatusDto status)
    {
        status.State = PackageUploadTicketState.Failed;
        status.IsUploading = false;
        status.IsExpired = true;
        status.Error = InterruptedError;

        return status;
    }

    private static string Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static object[] Key(PackageUploadTicketPayload ticket) => [ticket.Id, ticket.UserId, ticket.SpaceId];

    private static object[] Row(PackageUploadTicketPayload ticket, bool uploading) => [ticket.Id, ticket.UserId, ticket.ApiKeyId ?? 0, ticket.SpaceId, ticket.PackageId, ticket.PackageVersion, (short)ticket.Mode, (short)PackageUploadTicketState.Pending, uploading, ticket.BindsFile ? ticket.SizeBytes : (long?)null, ticket.Sha256, DateTimeOffset.FromUnixTimeSeconds(ticket.ExpiresAt).UtcDateTime];

    private DateTimeOffset Now() => (time ?? TimeProvider.System).GetUtcNow();

    private async Task ExecuteAsync(string sql, object[] values, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, sql, values);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<object> ScalarAsync(string sql, object[] values, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, sql, values);

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }

    // A null is sent untyped: Postgres takes its type from the column it is written to.
    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, IEnumerable<object> values)
    {
        var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });

        return command;
    }
}
