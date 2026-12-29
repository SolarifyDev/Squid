using System.Text.Json;
using Npgsql;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runs;

/// <inheritdoc cref="IAssistantRunStore"/>
public sealed class AssistantRunStore(AssistantDb db, ILiveSignal live) : IAssistantRunStore
{
    /// <summary>
    /// The claim, fairly: among the runs that can be claimed (queued; one a dead worker left, lease expired, in Running or Cancelling; one waiting for an approval whose expiry has passed), first a run woken from an approval
    /// (it still carries what it waited for, and the person who decided is watching), then the run of the person with the fewest runs in progress (Running or Cancelling with a live lease: so one person's many runs
    /// do not keep everyone else waiting), then the oldest. Queued and AwaitingApproval become Running; a Cancelling run stays Cancelling so its new worker ends it. <c>FOR UPDATE OF r SKIP LOCKED</c> keeps two replicas
    /// from getting the same run; counting the runs in progress once, from the small set that is in progress, keeps the claim on the partial index of the active runs however many runs have finished.
    /// </summary>
    public const string ClaimSql = """
        WITH busy AS (SELECT c2.user_id, count(*) AS runs FROM assistant_run r2 JOIN assistant_conversation c2 ON c2.id = r2.conversation_id WHERE r2.status IN ('Running', 'Cancelling') AND r2.lease_until >= now() AND c2.engine = 'builtin' GROUP BY c2.user_id)
        UPDATE assistant_run SET status = CASE WHEN status IN ('Queued', 'AwaitingApproval') THEN 'Running' ELSE status END, attempt = attempt + 1, takeovers = takeovers + CASE WHEN status IN ('Running', 'Cancelling') THEN 1 ELSE 0 END, lease_owner = $1, lease_until = now() + make_interval(secs => $2), started_date = COALESCE(started_date, now()), run_token_hash = NULL
        WHERE id = (SELECT r.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id LEFT JOIN busy ON busy.user_id = c.user_id WHERE ((c.engine = 'builtin' AND $3) OR (c.engine <> 'builtin' AND (r.awaiting_plan_id IS NOT NULL OR r.status = 'Cancelling'))) AND (r.status = 'Queued' OR (r.status IN ('Running', 'Cancelling') AND r.lease_until < now()) OR (r.status = 'AwaitingApproval' AND r.awaiting_until < now())) ORDER BY CASE WHEN r.awaiting_plan_id IS NOT NULL THEN 0 ELSE 1 END, COALESCE(busy.runs, 0), r.created_date FOR UPDATE OF r SKIP LOCKED LIMIT 1)
        RETURNING id, conversation_id, attempt, status, awaiting_plan_id, awaiting_tool_call_id, awaiting_arguments_json, awaiting_until, (SELECT c3.engine <> 'builtin' FROM assistant_conversation c3 WHERE c3.id = assistant_run.conversation_id)
        """;

    /// <summary>
    /// How many times in a row, without a saved turn in between, a run may be taken over from a worker that stopped on it (the lease ran out while it was Running) before the claim ends it instead. Every attempt restarts the turn count and the run's
    /// duration, so without a limit a run that keeps crashing its worker is claimed forever and keeps spending model tokens. A wake from an approval is not a takeover; a Cancelling run is always taken over, to end it.
    /// </summary>
    public const int MaxTakeovers = 3;

    /// <summary>The runs taken over too often, locked: Running, lease run out, taken over <see cref="MaxTakeovers"/> times without a saved turn.</summary>
    public const string ExhaustedIdsSql = "SELECT id FROM assistant_run WHERE status = 'Running' AND lease_until < now() AND takeovers >= $1 ORDER BY created_date FOR UPDATE SKIP LOCKED";

    /// <summary>Ends them: Failed, the attempt left as it was (so the fence stays: the last holder's late writes are refused), its token dead.</summary>
    public const string EndExhaustedSql = "UPDATE assistant_run SET status = 'Failed', error_kind = $2, error_message = $3, finished_date = now(), lease_until = now(), run_token_hash = NULL WHERE id = ANY($1) RETURNING id, input_tokens, output_tokens";

    /// <summary>The approvals the ended runs still waited for: nothing is left to apply them, so a person is not left to approve them. Before the runs' own update, as a decision takes its locks (the approval, then the run).</summary>
    public const string RejectPendingOfSql = "UPDATE plan_approval SET status = 3, decided_at = now() WHERE run_id = ANY($1) AND status = 1";

    /// <summary>The pause: the run (still Running, held by the attempt) waits for the approval, holding no lease.</summary>
    public const string PauseSql = "UPDATE assistant_run SET status = 'AwaitingApproval', awaiting_plan_id = $2, awaiting_tool_call_id = $3, awaiting_arguments_json = $4, awaiting_until = $5, lease_owner = NULL, lease_until = NULL, run_token_hash = NULL WHERE id = $1 AND status = 'Running'";

    /// <summary>
    /// First statement of the pause, before the run is locked: the pause and a person's decision (the approval row, then the run) serialise on the approval row, in the order the decision takes its locks. A decision then either
    /// commits before the pause looks (and <see cref="WakeIfDecidedSql"/> sees it) or waits for the pause to commit (and its own wake sees the run waiting). Without it a decision that had already tried to wake the still-running
    /// run, and commits after the pause read the approval, would wake nothing.
    /// </summary>
    public const string LockApprovalSql = "SELECT 1 FROM plan_approval WHERE plan_id = $1 FOR SHARE";

    /// <summary>Run in the pause's own transaction, under the run's row lock: an approval decided before the run was visibly waiting could not wake it (the wake needs the status), so the pause wakes it itself.</summary>
    public const string WakeIfDecidedSql = "UPDATE assistant_run SET status = 'Queued' WHERE id = $1 AND status = 'AwaitingApproval' AND EXISTS (SELECT 1 FROM plan_approval WHERE plan_id = $2 AND status <> 1)";

    /// <summary>The placeholder that said the call was waiting is the newest tool message of that call id (provider ids repeat across turns); the real result replaces it in place.</summary>
    public const string ReplaceToolMessageSql = "UPDATE assistant_message SET content_json = $3 WHERE conversation_id = $1 AND role = 'tool' AND seq = (SELECT MAX(seq) FROM assistant_message WHERE conversation_id = $1 AND role = 'tool' AND content_json::jsonb ->> 'ToolCallId' = $2)";

    /// <summary>Hands a settled run back to the computer it belongs to, in the transaction that settled it: Queued (a Cancelling one stays Cancelling, and is ended by the server's own worker at once), the approval's outcome as what its next attempt is asked.</summary>
    public const string RequeueForRunnerSql = "UPDATE assistant_run SET status = CASE WHEN status = 'Running' THEN 'Queued' ELSE status END, lease_owner = NULL, lease_until = now(), run_token_hash = NULL, input_kind = 'approval', input_text = $2, queued_date = now() WHERE id = $1";

    private const string ClearAwaitingSql = "UPDATE assistant_run SET awaiting_plan_id = NULL, awaiting_tool_call_id = NULL, awaiting_arguments_json = NULL, awaiting_until = NULL WHERE id = $1";

    /// <summary>A run that ends without completing leaves nothing for a person to approve. Run before the fence, so the locks are taken in the order a decision takes them (the approval, then the run).</summary>
    public const string RejectPendingSql = "UPDATE plan_approval SET status = 3, decided_at = now() WHERE run_id = $1 AND status = 1";

    /// <summary>The heartbeat: renews the lease only while the attempt still holds the run.</summary>
    public const string RenewSql = "UPDATE assistant_run SET lease_until = now() + make_interval(secs => $3) WHERE id = $1 AND attempt = $2 AND status IN ('Running', 'Cancelling') RETURNING status";

    /// <summary>The fence: locks the run's row when, and only when, the attempt still holds it. Every write of a run goes through it, in the transaction that makes the write.</summary>
    public const string FenceSql = "SELECT conversation_id FROM assistant_run WHERE id = $1 AND attempt = $2 AND status IN ('Running', 'Cancelling') FOR UPDATE";

    /// <summary>
    /// A clean release: a Running run goes back to Queued with no owner, so the next claim is a plain claim and not a takeover (a worker that is only shutting down has not failed the run, and a rolling deploy must not use up its
    /// <see cref="MaxTakeovers"/>). A Cancelling run stays Cancelling, with its lease let go, so its next worker ends it. Compare-and-set on the attempt: once Queued the old attempt's writes are refused, as they are after a takeover.
    /// </summary>
    public const string ReleaseSql = "UPDATE assistant_run SET status = CASE WHEN status = 'Running' THEN 'Queued' ELSE status END, lease_owner = CASE WHEN status = 'Running' THEN NULL ELSE lease_owner END, lease_until = now() WHERE id = $1 AND attempt = $2 AND status IN ('Running', 'Cancelling')";

    private const string OwnerSql = "SELECT user_id, space_id, title, engine, runner_id, harness FROM assistant_conversation WHERE id = $1";

    private const string MessagesSql = "SELECT content_json FROM assistant_message WHERE conversation_id = $1 ORDER BY seq";

    internal const string InsertMessageSql = "INSERT INTO assistant_message (conversation_id, seq, role, content_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3 FROM assistant_message WHERE conversation_id = $1";

    /// <summary>What a saved turn costs, and the proof that the run is getting somewhere: <c>takeovers</c> counts only the crashes since the last saved turn, so a long run that is taken over now and then never uses it up.</summary>
    public const string AddUsageSql = "UPDATE assistant_run SET input_tokens = input_tokens + $2, output_tokens = output_tokens + $3, takeovers = 0 WHERE id = $1";

    private const string TouchConversationSql = "UPDATE assistant_conversation SET updated_date = now() WHERE id = $1";

    internal const string InsertEventSql = "INSERT INTO assistant_event (run_id, seq, kind, payload_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3 FROM assistant_event WHERE run_id = $1";

    private const string FinishSql = "UPDATE assistant_run SET status = $2, error_kind = $3, error_message = $4, finished_date = now(), lease_until = now(), run_token_hash = NULL WHERE id = $1 RETURNING input_tokens, output_tokens";

    public Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, CancellationToken ct) => TryClaimAsync(owner, lease, true, ct);

    public async Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, bool includeBuiltin, CancellationToken ct)
    {
        await EndExhaustedAsync(ct).ConfigureAwait(false);

        var rows = await db.QueryAsync(ClaimSql, [owner, lease.TotalSeconds, includeBuiltin], ReadClaim, ct).ConfigureAwait(false);

        return rows.SingleOrDefault();
    }

    public async Task EndExhaustedAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var ids = (await AssistantDb.QueryAsync(connection, transaction, ExhaustedIdsSql, [MaxTakeovers], r => r.GetGuid(0), ct).ConfigureAwait(false)).ToArray();

        if (ids.Length == 0) return;

        await AssistantDb.ExecuteAsync(connection, transaction, RejectPendingOfSql, (object)ids).ConfigureAwait(false);

        var ended = await AssistantDb.QueryAsync(connection, transaction, EndExhaustedSql, [ids, nameof(AssistantRunErrorKind.AttemptsExhausted), ExhaustedMessage], r => (Id: r.GetGuid(0), Totals: (Input: r.GetInt64(1), Output: r.GetInt64(2))), ct).ConfigureAwait(false);

        foreach (var run in ended)
        {
            await Runners.LocalTurnStorage.SaveAndClearAsync(connection, transaction, run.Id, ct).ConfigureAwait(false);
            await InsertEventsAsync(connection, transaction, run.Id, FinalEvents(ExhaustedOutcome, run.Totals)).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        foreach (var run in ended) live.Changed(LiveTopic.AssistantRun(run.Id));
    }

    private static string ExhaustedMessage => $"The run was ended after its worker stopped on it {MaxTakeovers} times";

    private static RunOutcome ExhaustedOutcome => new(AssistantRunStatus.Failed, AssistantRunErrorKind.AttemptsExhausted, ExhaustedMessage);

    public async Task<AssistantRunStatus?> RenewLeaseAsync(Guid runId, int attempt, TimeSpan lease, CancellationToken ct)
    {
        var rows = await db.QueryAsync(RenewSql, [runId, attempt, lease.TotalSeconds], r => Enum.Parse<AssistantRunStatus>(r.GetString(0)), ct).ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> ReleaseLeaseAsync(Guid runId, int attempt, CancellationToken ct) => await db.ExecuteAsync(ReleaseSql, [runId, attempt], ct).ConfigureAwait(false) > 0;

    public async Task<RunOwner> FindOwnerAsync(Guid conversationId, CancellationToken ct)
    {
        var rows = await db.QueryAsync(OwnerSql, [conversationId], r => new RunOwner(r.GetInt32(0), r.GetInt32(1), r.GetString(2)) { Engine = r.GetString(3), RunnerId = r.IsDBNull(4) ? null : r.GetGuid(4), Harness = r.IsDBNull(5) ? null : r.GetString(5) }, ct).ConfigureAwait(false);

        return rows.SingleOrDefault();
    }

    public async Task<List<ModelMessage>> LoadMessagesAsync(Guid conversationId, CancellationToken ct) => await db.QueryAsync(MessagesSql, [conversationId], r => AssistantMessageJson.Deserialize(r.GetString(0)), ct).ConfigureAwait(false);

    public async Task<bool> AppendTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var conversationId = await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false);

        if (conversationId == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        await WriteTurnAsync(connection, transaction, conversationId.Value, runId, messages, usage).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return true;
    }

    public Task<bool> CompleteWithTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, IReadOnlyList<RunEvent> events, CancellationToken ct) => CompleteAsync(runId, attempt, new RunCompletion(messages, usage, events), ct);

    public async Task<bool> CompleteAsync(Guid runId, int attempt, RunCompletion completion, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var conversationId = await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false);

        if (conversationId == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        var outcome = new RunOutcome(AssistantRunStatus.Completed);

        await WriteTurnAsync(connection, transaction, conversationId.Value, runId, completion.Messages, completion.Usage).ConfigureAwait(false);
        await InsertEventsAsync(connection, transaction, runId, completion.Events).ConfigureAwait(false);

        var totals = await AssistantDb.QueryAsync(connection, transaction, FinishSql, [runId, outcome.Status.ToString(), null, null], r => (Input: r.GetInt64(0), Output: r.GetInt64(1)), ct).ConfigureAwait(false);

        await InsertEventsAsync(connection, transaction, runId, FinalEvents(outcome, totals.Single())).ConfigureAwait(false);

        if (completion.ClearsLocalTurn) await Runners.LocalTurnStorage.ClearAsync(connection, transaction, runId).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return true;
    }

    private static async Task WriteTurnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId, Guid runId, IReadOnlyList<ModelMessage> messages, ModelUsage usage)
    {
        foreach (var message in messages) await AssistantDb.ExecuteAsync(connection, transaction, InsertMessageSql, conversationId, AssistantMessageJson.RoleOf(message), AssistantMessageJson.Serialize(message)).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, AddUsageSql, runId, (long)usage.InputTokens, (long)usage.OutputTokens).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, TouchConversationSql, conversationId).ConfigureAwait(false);
    }

    public async Task<bool> AppendEventsAsync(Guid runId, int attempt, IReadOnlyList<RunEvent> events, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false) == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        await InsertEventsAsync(connection, transaction, runId, events).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return true;
    }

    public async Task<bool> PauseAsync(Guid runId, int attempt, RunPause pause, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, LockApprovalSql, pause.Awaiting.PlanId).ConfigureAwait(false);

        var conversationId = await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false);

        if (conversationId == null || !await MarkAwaitingAsync(connection, transaction, runId, pause.Awaiting).ConfigureAwait(false)) return await RollBackAsync(transaction).ConfigureAwait(false);

        foreach (var message in pause.Messages) await AssistantDb.ExecuteAsync(connection, transaction, InsertMessageSql, conversationId.Value, AssistantMessageJson.RoleOf(message), AssistantMessageJson.Serialize(message)).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, AddUsageSql, runId, (long)pause.Usage.InputTokens, (long)pause.Usage.OutputTokens).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, TouchConversationSql, conversationId.Value).ConfigureAwait(false);
        await InsertEventsAsync(connection, transaction, runId, pause.Events).ConfigureAwait(false);

        if (pause.ClearsLocalTurn) await Runners.LocalTurnStorage.ClearAsync(connection, transaction, runId).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, WakeIfDecidedSql, runId, pause.Awaiting.PlanId).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return true;
    }

    public async Task<bool> ResolveAwaitedAsync(Guid runId, int attempt, RunResolution resolution, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var conversationId = await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false);

        if (conversationId == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, ReplaceToolMessageSql, conversationId.Value, resolution.Replacement.ToolCallId, AssistantMessageJson.Serialize(resolution.Replacement)).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, ClearAwaitingSql, runId).ConfigureAwait(false);
        await InsertEventsAsync(connection, transaction, runId, resolution.Events).ConfigureAwait(false);

        if (resolution.NextInput != null) await AssistantDb.ExecuteAsync(connection, transaction, RequeueForRunnerSql, runId, resolution.NextInput).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return true;
    }

    public async Task<bool> FinishAsync(Guid runId, int attempt, RunOutcome outcome, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (outcome.Status != AssistantRunStatus.Completed) await AssistantDb.ExecuteAsync(connection, transaction, RejectPendingSql, runId).ConfigureAwait(false);

        if (await FenceAsync(connection, transaction, runId, attempt, ct).ConfigureAwait(false) == null) return await RollBackAsync(transaction).ConfigureAwait(false);

        if (outcome.SavesLocalTurn) await Runners.LocalTurnStorage.SaveAndClearAsync(connection, transaction, runId, ct).ConfigureAwait(false);

        var totals = await AssistantDb.QueryAsync(connection, transaction, FinishSql, [runId, outcome.Status.ToString(), outcome.ErrorKind?.ToString(), outcome.ErrorMessage], r => (Input: r.GetInt64(0), Output: r.GetInt64(1)), ct).ConfigureAwait(false);

        await InsertEventsAsync(connection, transaction, runId, FinalEvents(outcome, totals.Single())).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return true;
    }

    private static async Task<Guid?> FenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, int attempt, CancellationToken ct)
    {
        var rows = await AssistantDb.QueryAsync(connection, transaction, FenceSql, [runId, attempt], r => r.GetGuid(0), ct).ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private static async Task<bool> MarkAwaitingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, AwaitingApproval awaiting) => await AssistantDb.ExecuteAsync(connection, transaction, PauseSql, runId, awaiting.PlanId, awaiting.ToolCallId, awaiting.ArgumentsJson, awaiting.Until.UtcDateTime).ConfigureAwait(false) > 0;

    private static ClaimedRun ReadClaim(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), Enum.Parse<AssistantRunStatus>(r.GetString(3))) { Local = r.GetBoolean(8), Awaiting = r.IsDBNull(4) ? null : new AwaitingApproval(r.GetString(4), r.GetString(5), r.GetString(6), r.GetFieldValue<DateTimeOffset>(7)) };

    private static async Task<bool> RollBackAsync(NpgsqlTransaction transaction)
    {
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        return false;
    }

    internal static async Task InsertEventsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, IReadOnlyList<RunEvent> events)
    {
        foreach (var ev in events) await AssistantDb.ExecuteAsync(connection, transaction, InsertEventSql, runId, ev.Kind, ev.PayloadJson).ConfigureAwait(false);
    }

    internal static List<RunEvent> FinalEvents(RunOutcome outcome, (long Input, long Output) totals)
    {
        var events = new List<RunEvent>();

        if (outcome.Status == AssistantRunStatus.Failed) events.Add(new RunEvent(AssistantEventKinds.RunFailed, JsonSerializer.Serialize(new { kind = outcome.ErrorKind?.ToString(), message = outcome.ErrorMessage })));

        events.Add(new RunEvent(AssistantEventKinds.RunFinished, JsonSerializer.Serialize(new { status = outcome.Status.ToString(), inputTokens = totals.Input, outputTokens = totals.Output })));

        return events;
    }
}
