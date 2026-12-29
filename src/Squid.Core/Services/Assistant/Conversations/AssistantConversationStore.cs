using Npgsql;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;
using Squid.Core.Services.Assistant.Conversations.Exceptions;

namespace Squid.Core.Services.Assistant.Conversations;

/// <inheritdoc cref="IAssistantConversationStore"/>
public sealed class AssistantConversationStore(AssistantDb db, ILiveSignal live) : IAssistantConversationStore
{
    private const string UniqueViolation = "23505";

    /// <summary>The most runs a person may have in progress at once across their conversations (queued, working, cancelling or waiting for an approval). A message that would be one more is refused.</summary>
    public const int MaxActiveRunsPerUser = 10;

    /// <summary>Serialises the sends of one person across their conversations (a transaction-scoped lock, released with the transaction), so the cap is exact: two conversations sending at once cannot both take the last place.</summary>
    public const string LockUserRunsSql = "SELECT pg_advisory_xact_lock(4210731, $1)";

    public const string CountActiveRunsSql = "SELECT count(*) FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.user_id = $1 AND r.status IN ('Queued', 'Running', 'Cancelling', 'AwaitingApproval')";

    // The conversation with what a person sees of its engine: the computer's name, whether it was seen recently, and the harnesses it reported (for the harness's display name).
    private static readonly string ConversationColumns = "c.id, c.space_id, c.title, c.created_date, c.updated_date, c.engine, c.runner_id, c.harness, n.name, n.harnesses_json, (n.revoked_date IS NULL AND n.last_seen_date IS NOT NULL AND n.last_seen_date > now() - make_interval(secs => " + AssistantRunnerLimits.OnlineWindowSeconds + "))";

    private const string ConversationFrom = " FROM assistant_conversation c LEFT JOIN assistant_runner n ON n.id = c.runner_id";

    private const string RunColumns = "id, conversation_id, status, error_kind, error_message, input_tokens, output_tokens, created_date, started_date, finished_date";

    private static readonly string CreateSql = "INSERT INTO assistant_conversation (id, user_id, space_id, title, engine, runner_id, harness) VALUES ($1, $2, $3, $4, $5, $6, $7)";

    private static readonly string ListSql = "SELECT " + ConversationColumns + ConversationFrom + " WHERE c.user_id = $1 AND c.space_id = $2 ORDER BY c.updated_date DESC, c.id LIMIT $3 OFFSET $4";

    private const string CountSql = "SELECT count(*) FROM assistant_conversation WHERE user_id = $1 AND space_id = $2";

    private static readonly string FindSql = "SELECT " + ConversationColumns + ConversationFrom + " WHERE c.id = $1 AND c.user_id = $2";

    private const string MessagesSql = "SELECT seq, content_json, created_date FROM assistant_message WHERE conversation_id = $1 ORDER BY seq";

    private const string ActiveRunSql = "SELECT " + RunColumns + " FROM assistant_run WHERE conversation_id = $1 AND status IN ('Queued', 'Running', 'Cancelling', 'AwaitingApproval')";

    private const string LastRunSql = "SELECT " + RunColumns + " FROM assistant_run WHERE conversation_id = $1 ORDER BY created_date DESC, id LIMIT 1";

    private const string RunSql = "SELECT " + RunColumns + " FROM assistant_run WHERE conversation_id = $1 AND id = $2";

    private const string LockConversationSql = "SELECT id FROM assistant_conversation WHERE id = $1 AND user_id = $2 FOR UPDATE";

    private const string InsertMessageSql = "INSERT INTO assistant_message (conversation_id, seq, role, content_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, 'user', $2 FROM assistant_message WHERE conversation_id = $1 RETURNING seq, created_date";

    private const string TouchConversationSql = "UPDATE assistant_conversation SET updated_date = now(), title = CASE WHEN title = '' THEN $2 ELSE title END WHERE id = $1";

    private const string InsertRunSql = "INSERT INTO assistant_run (id, conversation_id, status, queued_date) VALUES ($1, $2, 'Queued', now()) RETURNING " + RunColumns;

    // A queued run, and one waiting for an approval, has no worker: it ends here, with the final event a stream waits for. A running one is only marked: its worker sees the mark at its next heartbeat and ends it.
    private const string CancelSql = "UPDATE assistant_run SET status = CASE WHEN status IN ('Queued', 'AwaitingApproval') THEN 'Cancelled' ELSE 'Cancelling' END, finished_date = CASE WHEN status IN ('Queued', 'AwaitingApproval') THEN now() ELSE finished_date END WHERE id = $1 AND conversation_id = $2 AND status IN ('Queued', 'Running', 'AwaitingApproval') RETURNING status, input_tokens, output_tokens";

    // Before the run's own update, so the locks are taken in the order a decision takes them (the approval, then the run): a person's approval and this cancel never wait for each other in a circle. Only for a run of this conversation that is waiting.
    private const string RejectAwaitedSql = "UPDATE plan_approval SET status = 3, decided_at = now() WHERE run_id = $1 AND status = 1 AND EXISTS (SELECT 1 FROM assistant_run WHERE id = $1 AND conversation_id = $2 AND status = 'AwaitingApproval')";

    private const string InsertFinalEventSql = "INSERT INTO assistant_event (run_id, seq, kind, payload_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3 FROM assistant_event WHERE run_id = $1";

    private const string HasActiveRunSql = "SELECT 1 FROM assistant_run WHERE conversation_id = $1 AND status IN ('Queued', 'Running', 'Cancelling', 'AwaitingApproval') LIMIT 1";

    // plan_approval has no foreign key to the run, so what a run left is removed by its id, whatever the approval's status; the rest of the conversation goes with its row (messages, runs and events cascade).
    private const string DeleteApprovalsSql = "DELETE FROM plan_approval WHERE run_id IN (SELECT id FROM assistant_run WHERE conversation_id = $1)";

    private const string DeleteConversationSql = "DELETE FROM assistant_conversation WHERE id = $1";

    private const string DeleteSpaceApprovalsSql = "DELETE FROM plan_approval WHERE run_id IN (SELECT r.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.space_id = $1)";

    private const string DeleteSpaceConversationsSql = "DELETE FROM assistant_conversation WHERE space_id = $1";

    private const string EventsSql = "SELECT seq, kind, payload_json, created_date FROM assistant_event WHERE run_id = $1 AND seq > $2 ORDER BY seq LIMIT $3";

    public Task<AssistantConversationDto> CreateAsync(int userId, int spaceId, string title, CancellationToken ct) => CreateAsync(userId, spaceId, title, AssistantEngineSelection.Builtin, ct);

    public async Task<AssistantConversationDto> CreateAsync(int userId, int spaceId, string title, AssistantEngineSelection engine, CancellationToken ct)
    {
        var id = Guid.NewGuid();

        await db.ExecuteAsync(CreateSql, [id, userId, spaceId, title ?? string.Empty, engine.Kind, engine.RunnerId, engine.Harness], ct).ConfigureAwait(false);

        return (await db.QueryAsync(FindSql, [id, userId], ReadConversation, ct).ConfigureAwait(false)).Single();
    }

    public async Task<PagedResult<AssistantConversationDto>> ListAsync(int userId, int spaceId, int skip, int take, CancellationToken ct)
    {
        var items = await db.QueryAsync(ListSql, [userId, spaceId, take, skip], ReadConversation, ct).ConfigureAwait(false);
        var total = await db.QueryAsync(CountSql, [userId, spaceId], r => (int)r.GetInt64(0), ct).ConfigureAwait(false);

        return new PagedResult<AssistantConversationDto> { Items = items, TotalCount = total.Single() };
    }

    public async Task<AssistantConversationDto> FindAsync(Guid conversationId, int userId, CancellationToken ct)
    {
        var rows = await db.QueryAsync(FindSql, [conversationId, userId], ReadConversation, ct).ConfigureAwait(false);

        return rows.SingleOrDefault();
    }

    public Task<List<AssistantMessageDto>> ListMessagesAsync(Guid conversationId, CancellationToken ct) => db.QueryAsync(MessagesSql, [conversationId], ReadMessage, ct);

    public async Task<AssistantRunDto> FindActiveRunAsync(Guid conversationId, CancellationToken ct) => (await db.QueryAsync(ActiveRunSql, [conversationId], ReadRun, ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<AssistantRunDto> FindLastRunAsync(Guid conversationId, CancellationToken ct) => (await db.QueryAsync(LastRunSql, [conversationId], ReadRun, ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<AssistantRunDto> FindRunAsync(Guid conversationId, Guid runId, CancellationToken ct) => (await db.QueryAsync(RunSql, [conversationId, runId], ReadRun, ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<AssistantMessageSentDto> SendAsync(Guid conversationId, int userId, string text, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await LockOwnConversationAsync(connection, transaction, conversationId, userId, ct).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, LockUserRunsSql, userId).ConfigureAwait(false);

        var message = await InsertUserMessageAsync(connection, transaction, conversationId, text, ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, TouchConversationSql, conversationId, TitleOf(text)).ConfigureAwait(false);

        var run = await InsertQueuedRunAsync(connection, transaction, conversationId, ct).ConfigureAwait(false);

        await EnsureWithinRunLimitAsync(connection, transaction, userId, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return new AssistantMessageSentDto { Message = message, Run = run };
    }

    public async Task<AssistantRunDto> CancelAsync(Guid conversationId, Guid runId, int userId, CancellationToken ct)
    {
        if (await FindAsync(conversationId, userId, ct).ConfigureAwait(false) == null) return null;

        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, RejectAwaitedSql, runId, conversationId).ConfigureAwait(false);

        var cancelled = await AssistantDb.QueryAsync(connection, transaction, CancelSql, [runId, conversationId], r => (Status: r.GetString(0), Input: r.GetInt64(1), Output: r.GetInt64(2)), ct).ConfigureAwait(false);

        if (cancelled.SingleOrDefault().Status == nameof(AssistantRunStatus.Cancelled)) await AssistantDb.ExecuteAsync(connection, transaction, InsertFinalEventSql, runId, AssistantEventKinds.RunFinished, FinishedPayload(cancelled.Single().Input, cancelled.Single().Output)).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        live.Changed(LiveTopic.AssistantRun(runId));

        return await FindRunAsync(conversationId, runId, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid conversationId, int userId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await LockOwnConversationAsync(connection, transaction, conversationId, userId, ct).ConfigureAwait(false);
        await EnsureNoActiveRunAsync(connection, transaction, conversationId, ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, DeleteApprovalsSql, conversationId).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, DeleteConversationSql, conversationId).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteBySpaceAsync(int spaceId, System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        var npgsql = (NpgsqlTransaction)transaction;

        await AssistantDb.ExecuteAsync(npgsql.Connection, npgsql, DeleteSpaceApprovalsSql, spaceId).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(npgsql.Connection, npgsql, DeleteSpaceConversationsSql, spaceId).ConfigureAwait(false);
    }

    public Task<List<AssistantEventDto>> ListEventsAsync(Guid runId, long after, int take, CancellationToken ct) => db.QueryAsync(EventsSql, [runId, after, take], ReadEvent, ct);

    private static async Task LockOwnConversationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId, int userId, CancellationToken ct)
    {
        var locked = await AssistantDb.QueryAsync(connection, transaction, LockConversationSql, [conversationId, userId], r => r.GetGuid(0), ct).ConfigureAwait(false);

        if (locked.Count == 0)
            throw new AssistantConversationNotFoundException(conversationId);
    }

    // After the insert, so a conversation that already has a run answers 409 first; the new run counts itself, and the transaction ends here without committing when it is over the limit.
    private static async Task EnsureWithinRunLimitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int userId, CancellationToken ct)
    {
        var active = (await AssistantDb.QueryAsync(connection, transaction, CountActiveRunsSql, [userId], r => r.GetInt64(0), ct).ConfigureAwait(false)).Single();

        if (active > MaxActiveRunsPerUser)
            throw new AssistantTooManyRunsException(MaxActiveRunsPerUser);
    }

    private static async Task EnsureNoActiveRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId, CancellationToken ct)
    {
        var active = await AssistantDb.QueryAsync(connection, transaction, HasActiveRunSql, [conversationId], r => r.GetInt32(0), ct).ConfigureAwait(false);

        if (active.Count > 0)
            throw new AssistantRunActiveException(conversationId);
    }

    private static async Task<AssistantMessageDto> InsertUserMessageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId, string text, CancellationToken ct)
    {
        var message = Message.Models.Assistant.ModelMessage.FromUser(text);
        var rows = await AssistantDb.QueryAsync(connection, transaction, InsertMessageSql, [conversationId, AssistantMessageJson.Serialize(message)], r => AssistantMessageJson.ToDto(r.GetInt32(0), message, r.GetFieldValue<DateTimeOffset>(1)), ct).ConfigureAwait(false);

        return rows.Single();
    }

    private static async Task<AssistantRunDto> InsertQueuedRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversationId, CancellationToken ct)
    {
        try
        {
            return (await AssistantDb.QueryAsync(connection, transaction, InsertRunSql, [Guid.NewGuid(), conversationId], ReadRun, ct).ConfigureAwait(false)).Single();
        }
        catch (PostgresException ex) when (ex.SqlState == UniqueViolation)
        {
            throw new AssistantRunActiveException(conversationId);
        }
    }

    private static string FinishedPayload(long inputTokens, long outputTokens) => System.Text.Json.JsonSerializer.Serialize(new { status = nameof(AssistantRunStatus.Cancelled), inputTokens, outputTokens });

    private static string TitleOf(string text)
    {
        var single = string.Join(' ', text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        return single.Length <= 60 ? single : single[..60].TrimEnd() + "…";
    }

    private static AssistantConversationDto ReadConversation(NpgsqlDataReader r) => new() { Id = r.GetGuid(0), SpaceId = r.GetInt32(1), Title = r.GetString(2), CreatedDate = r.GetFieldValue<DateTimeOffset>(3), UpdatedDate = r.GetFieldValue<DateTimeOffset>(4), Engine = ReadEngine(r) };

    private static AssistantEngineDto ReadEngine(NpgsqlDataReader r)
    {
        if (r.GetString(5) != AssistantEngineKinds.Local) return new AssistantEngineDto { Kind = AssistantEngineKinds.Builtin };

        var harness = r.IsDBNull(7) ? null : r.GetString(7);
        var harnesses = r.IsDBNull(9) ? null : r.GetString(9);

        return new AssistantEngineDto { Kind = AssistantEngineKinds.Local, RunnerId = r.IsDBNull(6) ? null : r.GetGuid(6), RunnerName = r.IsDBNull(8) ? null : r.GetString(8), Harness = harness, HarnessName = AssistantRunnerHarnesses.Find(harnesses, harness)?.DisplayName ?? harness, Online = !r.IsDBNull(10) && r.GetBoolean(10) };
    }

    private static AssistantMessageDto ReadMessage(NpgsqlDataReader r) => AssistantMessageJson.ToDto(r.GetInt32(0), AssistantMessageJson.Deserialize(r.GetString(1)), r.GetFieldValue<DateTimeOffset>(2));

    private static AssistantEventDto ReadEvent(NpgsqlDataReader r) => new() { Seq = r.GetInt64(0), Kind = r.GetString(1), PayloadJson = r.GetString(2), CreatedDate = r.GetFieldValue<DateTimeOffset>(3) };

    internal static AssistantRunDto ReadRun(NpgsqlDataReader r) => new()
    {
        Id = r.GetGuid(0),
        ConversationId = r.GetGuid(1),
        Status = Enum.Parse<AssistantRunStatus>(r.GetString(2)),
        ErrorKind = r.IsDBNull(3) ? null : Enum.Parse<AssistantRunErrorKind>(r.GetString(3)),
        ErrorMessage = r.IsDBNull(4) ? null : r.GetString(4),
        InputTokens = r.GetInt64(5),
        OutputTokens = r.GetInt64(6),
        CreatedDate = r.GetFieldValue<DateTimeOffset>(7),
        StartedDate = r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8),
        FinishedDate = r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9)
    };
}
