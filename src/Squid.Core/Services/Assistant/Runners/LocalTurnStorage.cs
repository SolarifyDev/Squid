using Npgsql;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runs;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>
/// What a local run's attempt reported and its harness did, read and cleared inside the transaction that ends the run. A run that ends without finishing its answer (stopped, failed, its computer gone, switched off, taken too often) still leaves what happened in the
/// conversation, in order; and whatever way the attempt ended, no row of it is left behind.
/// </summary>
public static class LocalTurnStorage
{
    private const string AttemptSql = "SELECT conversation_id, attempt FROM assistant_run WHERE id = $1";

    private const string TextsSql = "SELECT seq, text FROM assistant_run_text WHERE run_id = $1 AND attempt = $2 ORDER BY seq";

    private const string CallsSql = "SELECT tool_call_id, name, arguments_json, result_text, is_error, awaiting_plan_id, text_seq FROM assistant_run_tool_call WHERE run_id = $1 AND attempt = $2 ORDER BY seq";

    private const string ClearTextSql = "DELETE FROM assistant_run_text WHERE run_id = $1";

    private const string ClearCallsSql = "DELETE FROM assistant_run_tool_call WHERE run_id = $1";

    private const string TouchSql = "UPDATE assistant_conversation SET updated_date = now() WHERE id = $1";

    /// <summary>Drops what the attempt reported, once it became messages (or ended without any).</summary>
    public static async Task ClearAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId)
    {
        await AssistantDb.ExecuteAsync(connection, transaction, ClearTextSql, runId).ConfigureAwait(false);
        await AssistantDb.ExecuteAsync(connection, transaction, ClearCallsSql, runId).ConfigureAwait(false);
    }

    /// <summary>Stores the run's current attempt's turn as messages, in order, and clears it. Nothing is written for an attempt that reported nothing.</summary>
    public static async Task SaveAndClearAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, CancellationToken ct)
    {
        var run = (await AssistantDb.QueryAsync(connection, transaction, AttemptSql, [runId], r => (Conversation: r.GetGuid(0), Attempt: r.GetInt32(1)), ct).ConfigureAwait(false)).SingleOrDefault();
        var pieces = await AssistantDb.QueryAsync(connection, transaction, TextsSql, [runId, run.Attempt], r => new LocalTextPiece(r.GetInt32(0), r.GetString(1)), ct).ConfigureAwait(false);
        var calls = await AssistantDb.QueryAsync(connection, transaction, CallsSql, [runId, run.Attempt], r => new LocalToolCall(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6)), ct).ConfigureAwait(false);
        var messages = LocalTurnMessages.Build(new LocalTurn(pieces, calls));

        foreach (var message in messages) await AssistantDb.ExecuteAsync(connection, transaction, AssistantRunStore.InsertMessageSql, run.Conversation, AssistantMessageJson.RoleOf(message), AssistantMessageJson.Serialize(message)).ConfigureAwait(false);

        if (messages.Count > 0) await AssistantDb.ExecuteAsync(connection, transaction, TouchSql, run.Conversation).ConfigureAwait(false);

        await ClearAsync(connection, transaction, runId).ConfigureAwait(false);
    }
}
