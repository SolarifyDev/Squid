using System.Text.Json;
using Npgsql;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Settings.Idempotency;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary><see cref="IPlanApprovals"/> as rows of <c>plan_approval</c>, keyed by the token's id (unique), each statement on a connection of its own. A decision on a plan an assistant run waits for wakes this replica's run worker (<paramref name="wake"/>) once it is committed.</summary>
public sealed class PostgresPlanApprovals(SquidDbContext db, IdempotencySetting setting, IAssistantRunWake wake = null) : IPlanApprovals
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string RecordSql = """
        INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label, created_date)
        VALUES ($1, $2, $3, $4, $5, $6, $7::jsonb, $8, $9, $10, $11, $12, now())
        ON CONFLICT ON CONSTRAINT ux_plan_approval_plan_id DO NOTHING
        """;

    private const string FindSql = "SELECT status FROM plan_approval WHERE plan_id = $1 AND user_id = $2";

    public const string DecideSql = "UPDATE plan_approval SET status = $3, decided_by = $2, decided_at = now() WHERE plan_id = $1 AND user_id = $2 AND status = $4 AND expires_at > now() RETURNING run_id";

    // The assistant run that asked, if it waits for this plan, is queued again in the decision's own transaction (no row: no run waits, nothing to do). A second decision cannot get here (the row is no longer pending), and a run already woken no longer matches.
    public const string WakeRunSql = "UPDATE assistant_run SET status = 'Queued' WHERE id = $1 AND status = 'AwaitingApproval' AND awaiting_plan_id = $2";

    private const string GetSql = "SELECT a.plan_id, a.space_id, a.status, a.confirmation_json::text, a.expires_at, a.created_date, a.run_id, a.requester_origin, a.requester_label, r.conversation_id FROM plan_approval a LEFT JOIN assistant_run r ON r.id = a.run_id WHERE a.plan_id = $1 AND a.user_id = $2";

    private const string ListSql = "SELECT a.plan_id, a.space_id, a.status, a.confirmation_json::text, a.expires_at, a.created_date, a.run_id, a.requester_origin, a.requester_label, r.conversation_id FROM plan_approval a LEFT JOIN assistant_run r ON r.id = a.run_id WHERE a.user_id = $1 AND a.space_id = $2 AND a.status = $3 AND a.expires_at > now() ORDER BY a.created_date DESC, a.id DESC LIMIT $4 OFFSET $5";

    private const string CountPendingSql = "SELECT count(*) FROM plan_approval WHERE user_id = $1 AND space_id = $2 AND status = $3 AND expires_at > now()";

    private const string PurgeSql = "DELETE FROM plan_approval WHERE expires_at < now() - $1";

    private static readonly short Pending = (short)PlanApprovalStatus.Pending;

    public async Task RecordPendingAsync(PlanTokenPayload token, PlanConfirmationDto confirmation, PlanApprovalRequesterDto requester, Guid? runId, CancellationToken ct)
    {
        object[] values = [token.Id, token.UserId, token.ApiKeyId ?? 0, token.SpaceId, token.RequestHash, token.StateFingerprint, JsonSerializer.Serialize(confirmation, Json), Pending, DateTimeOffset.FromUnixTimeSeconds(token.ExpiresAt).UtcDateTime, (object)runId ?? DBNull.Value, (short)requester.Origin, (object)requester.Label ?? DBNull.Value];

        await ExecuteAsync(RecordSql, values, ct).ConfigureAwait(false);
    }

    public async Task<PlanApprovalStatus?> FindAsync(string planId, int userId, CancellationToken ct)
    {
        var rows = await ReadAsync(FindSql, [planId, userId], r => (PlanApprovalStatus?)(PlanApprovalStatus)r.GetInt16(0), ct).ConfigureAwait(false);

        return rows.FirstOrDefault();
    }

    public async Task<bool> DecideAsync(string planId, int userId, PlanApprovalStatus decision, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, DecideSql, [planId, userId, (short)decision, Pending]);

        command.Transaction = transaction;

        var decided = await ReadDecidedAsync(command, ct).ConfigureAwait(false);

        if (decided.Found && decided.RunId != null) await WakeRunAsync(connection, transaction, decided.RunId.Value, planId, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        if (decided.RunId != null) wake?.Signal();

        return decided.Found;
    }

    private static async Task<(bool Found, Guid? RunId)> ReadDecidedAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return (false, null);

        return (true, reader.IsDBNull(0) ? null : reader.GetGuid(0));
    }

    private static async Task WakeRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, string planId, CancellationToken ct)
    {
        await using var command = Command(connection, WakeRunSql, [runId, planId]);

        command.Transaction = transaction;

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<PlanApprovalDto> GetAsync(string planId, int userId, CancellationToken ct)
    {
        var rows = await ReadAsync(GetSql, [planId, userId], Approval, ct).ConfigureAwait(false);

        return rows.FirstOrDefault();
    }

    public async Task<PagedResult<PlanApprovalDto>> ListPendingAsync(int userId, int spaceId, PagedRequest page, CancellationToken ct)
    {
        var items = await ReadAsync(ListSql, [userId, spaceId, Pending, (long)page.Take, (long)page.Skip], Approval, ct).ConfigureAwait(false);
        var total = await ReadAsync(CountPendingSql, [userId, spaceId, Pending], r => r.GetInt64(0), ct).ConfigureAwait(false);

        return new PagedResult<PlanApprovalDto> { Items = items, TotalCount = (int)total.Single() };
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, PurgeSql, [setting.Retention]);

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static PlanApprovalDto Approval(NpgsqlDataReader reader) => new()
    {
        PlanId = reader.GetString(0),
        SpaceId = reader.GetInt32(1),
        Status = (PlanApprovalStatus)reader.GetInt16(2),
        Confirmation = JsonSerializer.Deserialize<PlanConfirmationDto>(reader.GetString(3), Json),
        ExpiresAt = reader.GetFieldValue<DateTimeOffset>(4),
        CreatedDate = reader.GetFieldValue<DateTimeOffset>(5),
        RunId = reader.IsDBNull(6) ? null : reader.GetGuid(6),
        ConversationId = reader.IsDBNull(9) ? null : reader.GetGuid(9),
        Requester = new PlanApprovalRequesterDto { Origin = reader.IsDBNull(7) ? CallerOrigin.None : (CallerOrigin)reader.GetInt16(7), Label = reader.IsDBNull(8) ? null : reader.GetString(8) }
    };

    private async Task ExecuteAsync(string sql, object[] values, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, sql, values);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<T>> ReadAsync<T>(string sql, object[] values, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<T>();

        while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add(read(reader));

        return rows;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });

        return command;
    }
}
