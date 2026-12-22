using Npgsql;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Runners;

/// <inheritdoc cref="IAssistantRunnerStore"/>
public sealed class AssistantRunnerStore(AssistantDb db, ILiveSignal live) : IAssistantRunnerStore
{
    /// <summary>A computer's sign of life is written at most this often, so a busy runner is not a write per call.</summary>
    public const int TouchSpacingSeconds = 5;

    public const string RevokedMessage = "The computer this conversation ran on was removed in Squid.";

    public static readonly string Columns = "id, user_id, name, platform, version, token_hash, harnesses_json, created_date, last_seen_date, revoked_date, (revoked_date IS NULL AND last_seen_date IS NOT NULL AND last_seen_date > now() - make_interval(secs => " + AssistantRunnerLimits.OnlineWindowSeconds + ")) AS online";

    private const string DeleteOpenPairingsSql = "DELETE FROM assistant_runner_pairing WHERE user_id = $1 OR expires_at < now() - interval '1 day'";

    private const string InsertPairingSql = "INSERT INTO assistant_runner_pairing (code_hash, user_id, expires_at) VALUES ($1, $2, now() + make_interval(secs => $3)) RETURNING expires_at";

    /// <summary>The code is spent and the computer made by one statement: two requests with the same code cannot both pair (the second finds the row used), and a code that expired pairs nothing.</summary>
    public static readonly string RedeemSql = "WITH used AS (UPDATE assistant_runner_pairing SET used_date = now() WHERE code_hash = $1 AND used_date IS NULL AND expires_at > now() AND (SELECT count(*) FROM assistant_runner n WHERE n.user_id = assistant_runner_pairing.user_id AND n.revoked_date IS NULL) < " + AssistantRunnerLimits.MaxRunnersPerUser + " RETURNING user_id) INSERT INTO assistant_runner (id, user_id, name, platform, version, token_hash, last_seen_date) SELECT $2, user_id, $3, $4, $5, $6, now() FROM used RETURNING " + Columns;

    private static readonly string ByTokenSql = "SELECT " + Columns + " FROM assistant_runner WHERE token_hash = $1";

    private static readonly string ByIdSql = "SELECT " + Columns + " FROM assistant_runner WHERE id = $1";

    private static readonly string TouchSql = "UPDATE assistant_runner SET last_seen_date = now() WHERE id = $1 AND revoked_date IS NULL AND (last_seen_date IS NULL OR last_seen_date < now() - make_interval(secs => " + TouchSpacingSeconds + "))";

    private const string PresenceSql = "UPDATE assistant_runner SET name = $2, platform = $3, version = $4, harnesses_json = $5, last_seen_date = now() WHERE id = $1 AND revoked_date IS NULL";

    private static readonly string ListSql = "SELECT " + Columns + " FROM assistant_runner WHERE user_id = $1 AND revoked_date IS NULL ORDER BY created_date DESC, id LIMIT $2 OFFSET $3";

    private const string CountSql = "SELECT count(*) FROM assistant_runner WHERE user_id = $1 AND revoked_date IS NULL";

    private const string RevokeSql = "UPDATE assistant_runner SET revoked_date = now() WHERE id = $1 AND user_id = $2 AND revoked_date IS NULL";

    private const string ActiveStatuses = "('Queued', 'Running', 'Cancelling', 'AwaitingApproval')";

    // Before the runs, so the locks are taken in the order a decision takes them (the approval, then the run).
    private const string RejectApprovalsSql = "UPDATE plan_approval SET status = 3, decided_at = now() WHERE status = 1 AND run_id IN (SELECT r.id FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.runner_id = $1 AND r.status IN " + ActiveStatuses + ")";

    private const string FailRunsSql = "UPDATE assistant_run r SET status = 'Failed', error_kind = $2, error_message = $3, finished_date = now(), lease_until = now(), run_token_hash = NULL FROM assistant_conversation c WHERE c.id = r.conversation_id AND c.runner_id = $1 AND r.status IN " + ActiveStatuses + " RETURNING r.id, r.input_tokens, r.output_tokens";

    private const string AnySql = "SELECT EXISTS (SELECT 1 FROM assistant_runner WHERE revoked_date IS NULL)";

    public async Task<DateTimeOffset> SavePairingAsync(int userId, string codeHash, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, DeleteOpenPairingsSql, userId).ConfigureAwait(false);

        var expires = await AssistantDb.QueryAsync(connection, transaction, InsertPairingSql, [codeHash, userId, (double)AssistantRunnerLimits.PairingLifetimeSeconds], r => r.GetFieldValue<DateTimeOffset>(0), ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return expires.Single();
    }

    public async Task<AssistantRunnerRecord> RedeemPairingAsync(string codeHash, Guid runnerId, string name, string platform, string version, string tokenHash, CancellationToken ct) => (await db.QueryAsync(RedeemSql, [codeHash, runnerId, name, platform, version, tokenHash], Read, ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<int> CountActiveAsync(int userId, CancellationToken ct) => (int)(await db.QueryAsync(CountSql, [userId], r => r.GetInt64(0), ct).ConfigureAwait(false)).Single();

    public async Task<AssistantRunnerRecord> FindByTokenHashAsync(string tokenHash, CancellationToken ct) => (await db.QueryAsync(ByTokenSql, [tokenHash], Read, ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task<AssistantRunnerRecord> FindAsync(Guid runnerId, CancellationToken ct) => (await db.QueryAsync(ByIdSql, [runnerId], Read, ct).ConfigureAwait(false)).SingleOrDefault();

    public async Task TouchAsync(Guid runnerId, CancellationToken ct) => await db.ExecuteAsync(TouchSql, [runnerId], ct).ConfigureAwait(false);

    public async Task<bool> UpdatePresenceAsync(Guid runnerId, string name, string platform, string version, string harnessesJson, CancellationToken ct) => await db.ExecuteAsync(PresenceSql, [runnerId, name, platform, version, harnessesJson], ct).ConfigureAwait(false) > 0;

    public async Task<PagedResult<AssistantRunnerRecord>> ListAsync(int userId, int skip, int take, CancellationToken ct)
    {
        var items = await db.QueryAsync(ListSql, [userId, take, skip], Read, ct).ConfigureAwait(false);
        var total = await db.QueryAsync(CountSql, [userId], r => (int)r.GetInt64(0), ct).ConfigureAwait(false);

        return new PagedResult<AssistantRunnerRecord> { Items = items, TotalCount = total.Single() };
    }

    public async Task<bool> RevokeAsync(Guid runnerId, int userId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await AssistantDb.ExecuteAsync(connection, transaction, RevokeSql, runnerId, userId).ConfigureAwait(false) == 0) return false;

        await AssistantDb.ExecuteAsync(connection, transaction, RejectApprovalsSql, runnerId).ConfigureAwait(false);

        var ended = await AssistantDb.QueryAsync(connection, transaction, FailRunsSql, [runnerId, nameof(AssistantRunErrorKind.RunnerRevoked), RevokedMessage], r => (Id: r.GetGuid(0), Totals: (Input: r.GetInt64(1), Output: r.GetInt64(2))), ct).ConfigureAwait(false);

        foreach (var run in ended)
        {
            await LocalTurnStorage.SaveAndClearAsync(connection, transaction, run.Id, ct).ConfigureAwait(false);
            await AssistantRunStore.InsertEventsAsync(connection, transaction, run.Id, AssistantRunStore.FinalEvents(new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.RunnerRevoked, RevokedMessage), run.Totals)).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        foreach (var run in ended) live.Changed(LiveTopic.AssistantRun(run.Id));

        return true;
    }

    public async Task<bool> AnyActiveAsync(CancellationToken ct) => (await db.QueryAsync(AnySql, [], r => r.GetBoolean(0), ct).ConfigureAwait(false)).Single();

    internal static AssistantRunnerRecord Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5).Trim(), r.GetString(6), r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.GetBoolean(10));
}
