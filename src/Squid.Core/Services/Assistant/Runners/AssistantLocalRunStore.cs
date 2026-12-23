using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runners;

/// <inheritdoc cref="IAssistantLocalRunStore"/>
public sealed class AssistantLocalRunStore(AssistantDb db, IAssistantRunStore runs, ILiveSignal live) : IAssistantLocalRunStore
{
    public const string OfflineMessage = "Your computer is not online, so the assistant could not start. Start the Squid agent on it and send the message again.";

    private const string Active = "('Running', 'Cancelling')";

    /// <summary>
    /// The claim of a runner: one statement, so two polls of one runner (or a runner and a takeover) never get the same run. Only a conversation bound to this runner; never a run waiting for the server to settle an approval (it still has its awaiting
    /// state); a run whose lease ran out is taken again (attempt + 1) and counts as a takeover. The token's hash is set by the same statement that raises the attempt, so only the attempt that holds the run has a token that works.
    /// </summary>
    public const string ClaimSql = """
        WITH picked AS (SELECT r.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.engine = 'local' AND c.runner_id = $1 AND r.awaiting_plan_id IS NULL AND (r.status = 'Queued' OR (r.status = 'Running' AND r.lease_until < now())) ORDER BY COALESCE(r.queued_date, r.created_date), r.id FOR UPDATE OF r SKIP LOCKED LIMIT 1),
        upd AS (UPDATE assistant_run r SET status = 'Running', attempt = r.attempt + 1, takeovers = r.takeovers + CASE WHEN r.status = 'Running' THEN 1 ELSE 0 END, lease_owner = 'runner:' || $1::text, lease_until = now() + make_interval(secs => $2), started_date = COALESCE(r.started_date, now()), run_token_hash = $3, runner_id = $1 FROM picked WHERE r.id = picked.id RETURNING r.id, r.conversation_id, r.attempt, r.input_kind, r.input_text)
        SELECT upd.id, upd.conversation_id, upd.attempt, c.user_id, c.space_id, c.title, c.harness, upd.input_kind, upd.input_text FROM upd JOIN assistant_conversation c ON c.id = upd.conversation_id
        """;

    private const string DropOlderTextSql = "DELETE FROM assistant_run_text WHERE run_id = $1 AND attempt < $2";

    private const string DropOlderToolCallsSql = "DELETE FROM assistant_run_tool_call WHERE run_id = $1 AND attempt < $2";

    /// <summary>A token works while its attempt holds the run: the status says the attempt is working, the lease has not run out, the conversation is a local one and the runner was not revoked.</summary>
    public const string ByRunTokenSql = "SELECT r.id, r.conversation_id, r.attempt, c.user_id, c.space_id, c.runner_id, c.harness, r.run_token_hash FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id JOIN assistant_runner n ON n.id = c.runner_id WHERE r.run_token_hash = $1 AND r.status IN " + Active + " AND r.lease_until >= now() AND c.engine = 'local' AND n.revoked_date IS NULL";

    private const string RunStateSql = "SELECT r.id, r.attempt, r.status, c.user_id, c.space_id, c.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE r.id = $1 AND c.runner_id = $2";

    // Whether the attempt has an apply that waits for a person (the same test as AwaitingSql), read by the statement that answers, so telling the runner costs no round trip.
    private const string AwaitingOfAttemptSql = "EXISTS (SELECT 1 FROM assistant_run_tool_call t WHERE t.run_id = r.id AND t.attempt = r.attempt AND t.awaiting_plan_id IS NOT NULL)";

    private const string HeartbeatSql = "UPDATE assistant_run r SET lease_until = now() + make_interval(secs => $4) FROM assistant_conversation c WHERE c.id = r.conversation_id AND r.id = $1 AND r.attempt = $2 AND c.runner_id = $3 AND r.status IN " + Active + " RETURNING r.status, " + AwaitingOfAttemptSql;

    private const string FenceRunnerSql = "SELECT r.status, " + AwaitingOfAttemptSql + " FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE r.id = $1 AND r.attempt = $2 AND c.runner_id = $3 AND r.status IN " + Active + " FOR UPDATE OF r";

    private const string RenewSql = "UPDATE assistant_run SET lease_until = now() + make_interval(secs => $2) WHERE id = $1";

    private const string InsertTextSql = "INSERT INTO assistant_run_text (run_id, attempt, seq, text) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING";

    private const string TextBytesSql = "SELECT COALESCE(SUM(octet_length(text)), 0) FROM assistant_run_text WHERE run_id = $1 AND attempt = $2";

    private const string InsertToolCallSql = "INSERT INTO assistant_run_tool_call (run_id, attempt, seq, tool_call_id, name, arguments_json, text_seq) SELECT $1, $2, COALESCE(MAX(seq), 0) + 1, $3, $4, $5, COALESCE((SELECT MAX(t.seq) FROM assistant_run_text t WHERE t.run_id = $1 AND t.attempt = $2), 0) FROM assistant_run_tool_call WHERE run_id = $1 AND attempt = $2";

    private const string AwaitingSql = "SELECT 1 FROM assistant_run_tool_call WHERE run_id = $1 AND attempt = $2 AND awaiting_plan_id IS NOT NULL LIMIT 1";

    private const string UpdateToolCallSql = "UPDATE assistant_run_tool_call SET result_text = $4, is_error = $5, awaiting_plan_id = $6 WHERE run_id = $1 AND attempt = $2 AND tool_call_id = $3";

    private const string FenceSql = AssistantRunStore.FenceSql;

    private const string TextsSql = "SELECT seq, text FROM assistant_run_text WHERE run_id = $1 AND attempt = $2 ORDER BY seq";

    private const string ToolCallsSql = "SELECT tool_call_id, name, arguments_json, result_text, is_error, awaiting_plan_id, text_seq FROM assistant_run_tool_call WHERE run_id = $1 AND attempt = $2 ORDER BY seq";

    private const string AnsweredBySql = "UPDATE assistant_run SET harness_version = $2, model = $3 WHERE id = $1";

    public const string OfflineWhileAnsweringMessage = "Your computer went offline while it was answering, so the answer stopped. Start the Squid agent on it and send the message again.";

    public const string SwitchedOffMessage = "An administrator switched off running the assistant on your own computer, so this conversation stopped.";

    /// <summary>
    /// The runs whose computer went away. Queued: it waited longer than <see cref="AssistantRunnerLimits.OfflineRunTimeout"/> (measured from when the run last became queued) and the computer was not seen within the online window; a run waiting for the server to settle an
    /// approval is not waiting for the computer. Running: its lease ran out and the computer has not been seen for <see cref="AssistantRunnerLimits.OfflineRunTimeout"/> (a runner that is merely late may still take it again; one that is gone never will).
    /// </summary>
    public static readonly string OfflineIdsSql = "SELECT r.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id JOIN assistant_runner n ON n.id = c.runner_id WHERE c.engine = 'local' AND r.awaiting_plan_id IS NULL AND ((r.status = 'Queued' AND COALESCE(r.queued_date, r.created_date) < now() - make_interval(secs => " + AssistantRunnerLimits.OfflineRunTimeoutSeconds + ") AND (n.last_seen_date IS NULL OR n.last_seen_date < now() - make_interval(secs => " + AssistantRunnerLimits.OnlineWindowSeconds + "))) OR (r.status = 'Running' AND r.lease_until < now() AND (n.last_seen_date IS NULL OR n.last_seen_date < now() - make_interval(secs => " + AssistantRunnerLimits.OfflineRunTimeoutSeconds + "))))";

    /// <summary>With "My computer" switched off nothing is handed to a computer any more, so every local run that has not ended ends (a run being cancelled is ended as cancelled by the server's worker, as always).</summary>
    public const string SwitchedOffIdsSql = "SELECT r.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.engine = 'local' AND r.status IN ('Queued', 'Running', 'AwaitingApproval')";

    private const string RejectPendingOfIdsSql = "UPDATE plan_approval SET status = 3, decided_at = now() WHERE status = 1 AND run_id IN (";

    private const string FailIdsSql = "UPDATE assistant_run SET status = 'Failed', error_kind = $1, error_message = CASE WHEN status = 'Queued' THEN $3 ELSE $2 END, finished_date = now(), lease_until = now(), run_token_hash = NULL WHERE status IN ('Queued', 'Running', 'AwaitingApproval') AND id IN (";

    private const string AnyWorkSql = "SELECT EXISTS (SELECT 1 FROM assistant_runner WHERE revoked_date IS NULL) OR EXISTS (SELECT 1 FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.engine = 'local' AND r.status IN ('Queued', 'Running', 'Cancelling', 'AwaitingApproval'))";

    public async Task<LocalClaim> ClaimAsync(Guid runnerId, string runTokenHash, CancellationToken ct)
    {
        await runs.EndExhaustedAsync(ct).ConfigureAwait(false);

        var claimed = (await db.QueryAsync(ClaimSql, [runnerId, AssistantRunnerLimits.Lease.TotalSeconds, runTokenHash], ReadClaim, ct).ConfigureAwait(false)).SingleOrDefault();

        if (claimed != null) await DropOlderAttemptsAsync(claimed, ct).ConfigureAwait(false);

        return claimed;
    }

    private async Task DropOlderAttemptsAsync(LocalClaim claimed, CancellationToken ct)
    {
        await db.ExecuteAsync(DropOlderTextSql, [claimed.RunId, claimed.Attempt], ct).ConfigureAwait(false);
        await db.ExecuteAsync(DropOlderToolCallsSql, [claimed.RunId, claimed.Attempt], ct).ConfigureAwait(false);
    }

    public async Task<AssistantRunIdentity> FindByRunTokenHashAsync(string runTokenHash, CancellationToken ct)
    {
        var rows = await db.QueryAsync(ByRunTokenSql, [runTokenHash], r => (Identity: new AssistantRunIdentity(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetGuid(5), r.IsDBNull(6) ? null : r.GetString(6)), Hash: r.GetString(7).Trim()), ct).ConfigureAwait(false);

        return rows.Count == 1 && AssistantRunnerCredentials.HashesEqual(rows[0].Hash, runTokenHash) ? rows[0].Identity : null;
    }

    public async Task<LocalRunState> FindRunAsync(Guid runId, Guid runnerId, CancellationToken ct) => (await db.QueryAsync(RunStateSql, [runId, runnerId], r => new LocalRunState(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetGuid(5)), ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<RunPulse> HeartbeatAsync(Guid runId, Guid runnerId, int attempt, CancellationToken ct) => (await db.QueryAsync(HeartbeatSql, [runId, attempt, runnerId, AssistantRunnerLimits.Lease.TotalSeconds], r => new RunPulse(r.GetString(0), r.GetBoolean(1)), ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<TextAppended> AppendTextAsync(Guid runId, Guid runnerId, int attempt, int seq, string text, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var held = (await AssistantDb.QueryAsync(connection, transaction, FenceRunnerSql, [runId, attempt, runnerId], r => new RunPulse(r.GetString(0), r.GetBoolean(1)), ct).ConfigureAwait(false)).SingleOrDefault();

        if (held == null) return new TextAppended(null, false);

        await AssistantDb.ExecuteAsync(connection, transaction, RenewSql, runId, AssistantRunnerLimits.Lease.TotalSeconds).ConfigureAwait(false);

        var stored = await AssistantDb.ExecuteAsync(connection, transaction, InsertTextSql, runId, attempt, seq, text).ConfigureAwait(false) > 0;

        if (stored) await EnsureWithinRunLimitAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false);

        if (stored) await AssistantDb.ExecuteAsync(connection, transaction, AssistantRunStore.InsertEventSql, runId, AssistantEventKinds.TextDelta, System.Text.Json.JsonSerializer.Serialize(new { text })).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return new TextAppended(held.Status, !stored, held.AwaitingApproval);
    }

    private static async Task EnsureWithinRunLimitAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, Guid runId, int attempt, CancellationToken ct)
    {
        var bytes = (await AssistantDb.QueryAsync(connection, transaction, TextBytesSql, [runId, attempt], r => r.GetInt64(0), ct).ConfigureAwait(false)).Single();

        if (bytes > AssistantRunnerLimits.MaxTextBytesPerRun)
            throw new RunnerTextTooLongException($"one run carries at most {AssistantRunnerLimits.MaxTextBytesPerRun} bytes");
    }

    public async Task<ToolCallBegun> BeginToolCallAsync(Guid runId, int attempt, string toolCallId, string name, string argumentsJson, RunEvent started, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if ((await AssistantDb.QueryAsync(connection, transaction, FenceSql, [runId, attempt], r => r.GetGuid(0), ct).ConfigureAwait(false)).Count == 0) return new ToolCallBegun(false, false);

        var waiting = (await AssistantDb.QueryAsync(connection, transaction, AwaitingSql, [runId, attempt], r => r.GetInt32(0), ct).ConfigureAwait(false)).Count > 0;

        await AssistantDb.ExecuteAsync(connection, transaction, RenewSql, runId, AssistantRunnerLimits.Lease.TotalSeconds).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, InsertToolCallSql, runId, attempt, toolCallId, name, argumentsJson).ConfigureAwait(false);
        await AssistantRunStore.InsertEventsAsync(connection, transaction, runId, [started]).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return new ToolCallBegun(true, waiting);
    }

    public async Task<bool> FinishToolCallAsync(Guid runId, int attempt, string toolCallId, string resultText, bool isError, string awaitingPlanId, RunEvent finished, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if ((await AssistantDb.QueryAsync(connection, transaction, FenceSql, [runId, attempt], r => r.GetGuid(0), ct).ConfigureAwait(false)).Count == 0) return false;

        await AssistantDb.ExecuteAsync(connection, transaction, RenewSql, runId, AssistantRunnerLimits.Lease.TotalSeconds).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, UpdateToolCallSql, runId, attempt, toolCallId, resultText, isError, awaitingPlanId).ConfigureAwait(false);

        if (awaitingPlanId == null) await AssistantRunStore.InsertEventsAsync(connection, transaction, runId, [finished]).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return true;
    }

    public async Task<LocalTurn> LoadTurnAsync(Guid runId, int attempt, CancellationToken ct)
    {
        var pieces = await db.QueryAsync(TextsSql, [runId, attempt], r => new LocalTextPiece(r.GetInt32(0), r.GetString(1)), ct).ConfigureAwait(false);
        var calls = await db.QueryAsync(ToolCallsSql, [runId, attempt], r => new LocalToolCall(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6)), ct).ConfigureAwait(false);

        return new LocalTurn(pieces, calls);
    }

    public async Task RecordAnsweredByAsync(Guid runId, string harnessVersion, string model, CancellationToken ct) => await db.ExecuteAsync(AnsweredBySql, [runId, harnessVersion, model], ct).ConfigureAwait(false);

    public Task<int> FailOfflineAsync(CancellationToken ct) => EndAsync(OfflineIdsSql, AssistantRunErrorKind.RunnerOffline, OfflineWhileAnsweringMessage, OfflineMessage, ct);

    public Task<int> FailSwitchedOffAsync(CancellationToken ct) => EndAsync(SwitchedOffIdsSql, AssistantRunErrorKind.AssistantDisabled, SwitchedOffMessage, SwitchedOffMessage, ct);

    public async Task<bool> AnyWorkAsync(CancellationToken ct) => (await db.QueryAsync(AnyWorkSql, [], r => r.GetBoolean(0), ct).ConfigureAwait(false)).Single();

    // One transaction: the approvals the runs waited for are rejected (first, as a decision takes its locks), the runs end Failed, and what each reported and its harness did is stored in order and cleared; then their final events.
    // A run that had been queued says the queue's sentence; one that was answering says it went away while answering.
    private async Task<int> EndAsync(string idsSql, AssistantRunErrorKind kind, string answeringMessage, string queuedMessage, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var statuses = (await AssistantDb.QueryAsync(connection, transaction, idsSql.Replace("SELECT r.id FROM", "SELECT r.id, r.status FROM", StringComparison.Ordinal), [], r => (Id: r.GetGuid(0), Status: r.GetString(1)), ct).ConfigureAwait(false)).ToDictionary(x => x.Id, x => x.Status);

        if (statuses.Count == 0) return 0;

        await AssistantDb.ExecuteAsync(connection, transaction, RejectPendingOfIdsSql + idsSql + ")").ConfigureAwait(false);

        var ended = await AssistantDb.QueryAsync(connection, transaction, FailIdsSql + idsSql + ") RETURNING id, input_tokens, output_tokens", [kind.ToString(), answeringMessage, queuedMessage], r => (Id: r.GetGuid(0), Totals: (Input: r.GetInt64(1), Output: r.GetInt64(2))), ct).ConfigureAwait(false);

        foreach (var run in ended)
        {
            var message = statuses.GetValueOrDefault(run.Id) == "Queued" ? queuedMessage : answeringMessage;

            await LocalTurnStorage.SaveAndClearAsync(connection, transaction, run.Id, ct).ConfigureAwait(false);
            await AssistantRunStore.InsertEventsAsync(connection, transaction, run.Id, AssistantRunStore.FinalEvents(new RunOutcome(AssistantRunStatus.Failed, kind, message), run.Totals)).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        foreach (var run in ended) live.Changed(LiveTopic.AssistantRun(run.Id));

        return ended.Count;
    }

    private static LocalClaim ReadClaim(Npgsql.NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? Squid.Message.Models.Assistant.Runners.AssistantRunnerProtocol.InputMessage : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8));
}
