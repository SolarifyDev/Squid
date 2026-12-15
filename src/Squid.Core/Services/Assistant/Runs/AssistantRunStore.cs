using System.Text.Json;
using Npgsql;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runs;

/// <inheritdoc cref="IAssistantRunStore"/>
public sealed class AssistantRunStore(AssistantDb db) : IAssistantRunStore
{
    /// <summary>The claim: the oldest queued run, or one a dead worker left (lease expired) in Running or Cancelling. Queued becomes Running; a Cancelling run stays Cancelling so its new worker ends it.</summary>
    public const string ClaimSql = """
        UPDATE assistant_run SET status = CASE WHEN status = 'Queued' THEN 'Running' ELSE status END, attempt = attempt + 1, lease_owner = $1, lease_until = now() + make_interval(secs => $2), started_date = COALESCE(started_date, now())
        WHERE id = (SELECT id FROM assistant_run WHERE status = 'Queued' OR (status IN ('Running', 'Cancelling') AND lease_until < now()) ORDER BY created_date FOR UPDATE SKIP LOCKED LIMIT 1)
        RETURNING id, conversation_id, attempt, status
        """;

    /// <summary>The heartbeat: renews the lease only while the attempt still holds the run.</summary>
    public const string RenewSql = "UPDATE assistant_run SET lease_until = now() + make_interval(secs => $3) WHERE id = $1 AND attempt = $2 AND status IN ('Running', 'Cancelling') RETURNING status";

    /// <summary>The fence: locks the run's row when, and only when, the attempt still holds it. Every write of a run goes through it, in the transaction that makes the write.</summary>
    public const string FenceSql = "SELECT conversation_id FROM assistant_run WHERE id = $1 AND attempt = $2 AND status IN ('Running', 'Cancelling') FOR UPDATE";

    private const string ReleaseSql = "UPDATE assistant_run SET lease_until = now() WHERE id = $1 AND attempt = $2 AND status IN ('Running', 'Cancelling')";

    private const string OwnerSql = "SELECT user_id, space_id, title FROM assistant_conversation WHERE id = $1";

    private const string MessagesSql = "SELECT content_json FROM assistant_message WHERE conversation_id = $1 ORDER BY seq";

    private const string InsertMessageSql = "INSERT INTO assistant_message (conversation_id, seq, role, content_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3 FROM assistant_message WHERE conversation_id = $1";

    private const string AddUsageSql = "UPDATE assistant_run SET input_tokens = input_tokens + $2, output_tokens = output_tokens + $3 WHERE id = $1";

    private const string TouchConversationSql = "UPDATE assistant_conversation SET updated_date = now() WHERE id = $1";

    private const string InsertEventSql = "INSERT INTO assistant_event (run_id, seq, kind, payload_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3 FROM assistant_event WHERE run_id = $1";

    private const string FinishSql = "UPDATE assistant_run SET status = $2, error_kind = $3, error_message = $4, finished_date = now(), lease_until = now() WHERE id = $1 RETURNING input_tokens, output_tokens";

    public async Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, CancellationToken ct)
    {
        var rows = await db.QueryAsync(ClaimSql, [owner, lease.TotalSeconds], r => new ClaimedRun(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), Enum.Parse<AssistantRunStatus>(r.GetString(3))), ct).ConfigureAwait(false);

        return rows.SingleOrDefault();
    }

    public async Task<AssistantRunStatus?> RenewLeaseAsync(Guid runId, int attempt, TimeSpan lease, CancellationToken ct)
    {
        var rows = await db.QueryAsync(RenewSql, [runId, attempt, lease.TotalSeconds], r => Enum.Parse<AssistantRunStatus>(r.GetString(0)), ct).ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> ReleaseLeaseAsync(Guid runId, int attempt, CancellationToken ct) => await db.ExecuteAsync(ReleaseSql, [runId, attempt], ct).ConfigureAwait(false) > 0;

    public async Task<RunOwner> FindOwnerAsync(Guid conversationId, CancellationToken ct)
    {
        var rows = await db.QueryAsync(OwnerSql, [conversationId], r => new RunOwner(r.GetInt32(0), r.GetInt32(1), r.GetString(2)), ct).ConfigureAwait(false);

        return rows.SingleOrDefault();
    }

    public async Task<List<ModelMessage>> LoadMessagesAsync(Guid conversationId, CancellationToken ct) => await db.QueryAsync(MessagesSql, [conversationId], r => AssistantMessageJson.Deserialize(r.GetString(0)), ct).ConfigureAwait(false);

    public async Task<bool> AppendTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var conversationId = await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false);

        if (conversationId == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        foreach (var message in messages) await AssistantDb.ExecuteAsync(connection, transaction, InsertMessageSql, conversationId.Value, AssistantMessageJson.RoleOf(message), AssistantMessageJson.Serialize(message)).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, AddUsageSql, runId, (long)usage.InputTokens, (long)usage.OutputTokens).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, TouchConversationSql, conversationId.Value).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return true;
    }

    public async Task<bool> AppendEventsAsync(Guid runId, int attempt, IReadOnlyList<RunEvent> events, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false) == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        await InsertEventsAsync(connection, transaction, runId, events).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return true;
    }

    public async Task<bool> FinishAsync(Guid runId, int attempt, RunOutcome outcome, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false) == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        var totals = await AssistantDb.QueryAsync(connection, transaction, FinishSql, [runId, outcome.Status.ToString(), outcome.ErrorKind?.ToString(), outcome.ErrorMessage], r => (Input: r.GetInt64(0), Output: r.GetInt64(1)), ct).ConfigureAwait(false);

        await InsertEventsAsync(connection, transaction, runId, FinalEvents(outcome, totals.Single())).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return true;
    }

    private static async Task<Guid?> FenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, int attempt, CancellationToken ct)
    {
        var rows = await AssistantDb.QueryAsync(connection, transaction, FenceSql, [runId, attempt], r => r.GetGuid(0), ct).ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private static async Task<bool> RollBackAsync(NpgsqlTransaction transaction)
    {
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        return false;
    }

    private static async Task InsertEventsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, IReadOnlyList<RunEvent> events)
    {
        foreach (var ev in events) await AssistantDb.ExecuteAsync(connection, transaction, InsertEventSql, runId, ev.Kind, ev.PayloadJson).ConfigureAwait(false);
    }

    private static List<RunEvent> FinalEvents(RunOutcome outcome, (long Input, long Output) totals)
    {
        var events = new List<RunEvent>();

        if (outcome.Status == AssistantRunStatus.Failed) events.Add(new RunEvent(AssistantEventKinds.RunFailed, JsonSerializer.Serialize(new { kind = outcome.ErrorKind?.ToString(), message = outcome.ErrorMessage })));

        events.Add(new RunEvent(AssistantEventKinds.RunFinished, JsonSerializer.Serialize(new { status = outcome.Status.ToString(), inputTokens = totals.Input, outputTokens = totals.Output })));

        return events;
    }
}
