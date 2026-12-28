using Npgsql;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Setups;

/// <inheritdoc cref="IAppSetupStore"/>
public sealed class AppSetupStore(AssistantDb db, ILiveSignal live) : IAppSetupStore
{
    private const string OpenIndex = "ux_app_setup_run_open_package";

    private const string LockSpaceSql = "SELECT pg_advisory_xact_lock(hashtext('app_setup_run'), $1)";

    private const string CountOpenSql = "SELECT count(*) FILTER (WHERE user_id = $2), count(*) FROM app_setup_run WHERE space_id = $1 AND status IN ('Queued', 'Running', 'Waiting')";

    private const string InsertSql = """
        INSERT INTO app_setup_run (space_id, user_id, api_key_id, sign_in_version, project_id, name, machine_id, package_id, version, container_port, health_path, protected_variables, status, step, seen_project_id, seen_deployment_id, package_sha256)
        SELECT $1, $2, $3::int, $4::int, $5::int, $6::text, $7::int, $8, $9, $10::int, $11::text, $12::text, 'Queued', 'Prepare', COALESCE((SELECT max(id) FROM project), 0), COALESCE((SELECT max(id) FROM deployment), 0),
            COALESCE($13::text, (SELECT p.sha256 FROM builtin_package p JOIN external_feed f ON f.id = p.feed_id WHERE f.space_id = $1 AND f.feed_type = 'BuiltIn' AND lower(p.package_id) = lower($8) AND p.version = $9))
        RETURNING id
        """;

    /// <summary>A run left by a server that stopped counts that against it; one that is only queued does not. SKIP LOCKED: of two servers one gets the run, the other nothing.</summary>
    public const string ClaimSql = """
        UPDATE app_setup_run SET status = 'Running', claim = claim + 1, failures = failures + CASE WHEN status = 'Running' THEN 1 ELSE 0 END, lease_owner = $2, lease_until = now() + make_interval(secs => $3)
        WHERE id = (SELECT id FROM app_setup_run WHERE id = $1 AND failures < $4 AND (status = 'Queued' OR (status = 'Running' AND lease_until < now())) FOR UPDATE SKIP LOCKED)
        RETURNING claim
        """;

    /// <summary>The fence: what every write of a holder asks.</summary>
    private const string Held = "id = $1 AND claim = $2 AND status = 'Running'";

    private const string RenewSql = $"UPDATE app_setup_run SET lease_until = now() + make_interval(secs => $3) WHERE {Held}";

    private const string ReleaseSql = $"UPDATE app_setup_run SET status = 'Queued', lease_owner = NULL, lease_until = NULL, failures = failures + $3 WHERE {Held}";

    private const string BeginPublishSql = $"UPDATE app_setup_run SET step = 'Publish' WHERE {Held}";

    private const string ReadVariablesSql = $"SELECT protected_variables FROM app_setup_run WHERE {Held}";

    private const string AddAttemptSql = "INSERT INTO app_setup_attempt (run_id, number) VALUES ($1, 1) ON CONFLICT (run_id, number) DO NOTHING";

    private const string WaitSql = $"UPDATE app_setup_run SET status = 'Waiting', step = 'Verify', waiting_for = 'deployment', project_id = $3, protected_variables = NULL, failures = 0, lease_owner = NULL, lease_until = NULL WHERE {Held}";

    private const string AttemptDeploymentSql = "UPDATE app_setup_attempt SET deployment_id = $2, task_id = $3 WHERE run_id = $1 AND finished_date IS NULL";

    private const string FinishSql = $"UPDATE app_setup_run SET status = $3, result_code = $4, result_detail = $5, finished_date = now(), protected_variables = NULL, waiting_for = NULL, lease_owner = NULL, lease_until = NULL WHERE {Held}";

    private const string FinishAttemptSql = "UPDATE app_setup_attempt SET result_code = $2, result_detail = $3, finished_date = now() WHERE run_id = $1 AND finished_date IS NULL";

    /// <summary>Only in the first step. It asks the run's own row, which <see cref="BeginPublishSql"/> changes, so of a cancellation and a publish that meet, whichever comes second sees the first.</summary>
    private const string CancelSql = "UPDATE app_setup_run SET status = 'Cancelled', finished_date = now(), protected_variables = NULL, lease_owner = NULL, lease_until = NULL WHERE id = $1 AND status IN ('Queued', 'Running') AND step = 'Prepare'";

    /// <summary>What a run waits for has happened: its task is over or gone, or the app or its space is.</summary>
    private const string WakeSql = """
        UPDATE app_setup_run r SET status = 'Queued', waiting_for = NULL FROM app_setup_attempt a
        WHERE a.run_id = r.id AND a.finished_date IS NULL AND r.status = 'Waiting'
          AND (NOT EXISTS (SELECT 1 FROM server_task t WHERE t.id = a.task_id AND t.state NOT IN ('Success', 'Failed', 'Cancelled', 'TimedOut'))
               OR NOT EXISTS (SELECT 1 FROM project p WHERE p.id = r.project_id) OR NOT EXISTS (SELECT 1 FROM space s WHERE s.id = r.space_id))
        """;

    private const string EndInterruptedSql = """
        WITH ended AS (
            UPDATE app_setup_run SET status = 'Failed', result_code = $2, finished_date = now(), protected_variables = NULL, lease_owner = NULL, lease_until = NULL
            WHERE failures >= $1 AND (status = 'Queued' OR (status = 'Running' AND lease_until < now())) RETURNING id),
        attempts AS (UPDATE app_setup_attempt a SET result_code = $2, finished_date = now() FROM ended WHERE a.run_id = ended.id AND a.finished_date IS NULL)
        SELECT id FROM ended
        """;

    private const string DueSql = "SELECT id FROM app_setup_run WHERE status = 'Queued' OR (status = 'Running' AND lease_until < now()) ORDER BY id LIMIT $1";

    private const string TryLockCleanUpSql = "SELECT pg_try_advisory_xact_lock(hashtext('app_setup_run_clean_up'))";

    private const string SpacesWithFinishedSql = "SELECT DISTINCT space_id FROM app_setup_run WHERE finished_date IS NOT NULL ORDER BY space_id";

    private const string DeleteFinishedSql = "DELETE FROM app_setup_run WHERE id IN (SELECT id FROM app_setup_run WHERE space_id = $1 AND finished_date < now() - make_interval(secs => $2) ORDER BY finished_date LIMIT $3)";

    /// <summary>An app is its package: a run that never got to make the project counts too.</summary>
    private const string DeleteAllButLastSql = """
        DELETE FROM app_setup_run WHERE id IN (
            SELECT id FROM (SELECT id, row_number() OVER (PARTITION BY lower(package_id) ORDER BY id DESC) AS place FROM app_setup_run WHERE space_id = $1 AND finished_date IS NOT NULL) finished WHERE place > $2 LIMIT $3)
        """;

    public async Task<int?> AddAsync(AppSetupRun run, AppSetupExtras extras, AppSetupLimits limits, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, LockSpaceSql, run.SpaceId).ConfigureAwait(false);
        await EnsureWithinLimitsAsync(connection, transaction, run, limits, ct).ConfigureAwait(false);

        try
        {
            object[] values = [run.SpaceId, run.UserId, run.ApiKeyId, run.SignInVersion, run.ProjectId, run.Name, run.MachineId, run.PackageId, run.Version, run.ContainerPort, run.HealthPath, extras.ProtectedVariables, run.PackageSha256];
            var ids = await AssistantDb.QueryAsync(connection, transaction, InsertSql, values, r => r.GetInt32(0), ct).ConfigureAwait(false);

            await PublicValueConfirmations.InsertAsync(transaction, extras.ConfirmedPublicValues, ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);

            return ids.Single();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.ConstraintName == OpenIndex)
        {
            return null;
        }
    }

    private static async Task EnsureWithinLimitsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AppSetupRun run, AppSetupLimits limits, CancellationToken ct)
    {
        var open = (await AssistantDb.QueryAsync(connection, transaction, CountOpenSql, [run.SpaceId, run.UserId], r => (Person: r.GetInt64(0), Space: r.GetInt64(1)), ct).ConfigureAwait(false)).Single();

        if (open.Person >= limits.PerPerson) throw new AppSetupLimitReachedException(limits.PerPerson, true);
        if (open.Space >= limits.PerSpace) throw new AppSetupLimitReachedException(limits.PerSpace, false);
    }

    public async Task<int?> ClaimAsync(int runId, string owner, TimeSpan lease, int maxFailures, CancellationToken ct)
    {
        var claims = await db.QueryAsync(ClaimSql, [runId, owner, lease.TotalSeconds, maxFailures], r => r.GetInt32(0), ct).ConfigureAwait(false);

        if (claims.Count == 0) return null;

        live.Changed(LiveTopic.AppSetup(runId));

        return claims[0];
    }

    public async Task<bool> RenewAsync(int runId, int claim, TimeSpan lease, CancellationToken ct) => await db.ExecuteAsync(RenewSql, [runId, claim, lease.TotalSeconds], ct).ConfigureAwait(false) > 0;

    // Not stopped with the server that lets go: another one can take the run at once instead of after the lease.
    public Task ReleaseAsync(int runId, int claim, bool failed) => db.ExecuteAsync(ReleaseSql, [runId, claim, failed ? 1 : 0], CancellationToken.None);

    public Task<bool> BeginPublishAsync(int runId, int claim, CancellationToken ct) => WriteAsync(runId, claim, BeginPublishSql, [], (AddAttemptSql, []), ct);

    public async Task<(bool IsHeld, string Value)> ReadVariablesAsync(int runId, int claim, CancellationToken ct)
    {
        var found = await db.QueryAsync(ReadVariablesSql, [runId, claim], r => r.IsDBNull(0) ? null : r.GetString(0), ct).ConfigureAwait(false);

        return (found.Count > 0, found.FirstOrDefault());
    }

    public async Task WaitForDeploymentAsync(int runId, int claim, AppSetupDeployment deployment, CancellationToken ct)
    {
        if (!await WriteAsync(runId, claim, WaitSql, [deployment.ProjectId], (AttemptDeploymentSql, [deployment.DeploymentId, deployment.TaskId]), ct).ConfigureAwait(false)) return;

        // A deployment that ended before the run was waiting woke nobody. Asked after the commit, so one of the two sees the other; not on the holder's token, which may end now that nobody holds the run.
        await WakeAsync($"{WakeSql} AND r.id = $1 RETURNING r.id", [runId], CancellationToken.None).ConfigureAwait(false);
    }

    public Task FinishAsync(int runId, int claim, AppSetupOutcome outcome, CancellationToken ct) => WriteAsync(runId, claim, FinishSql, [outcome.Status.ToString(), outcome.Code, outcome.Detail], (FinishAttemptSql, [outcome.Code, outcome.Detail]), ct);

    // The run's row and its attempt together, or neither. The run's row comes first: it is where the claim is checked, and it stays locked for the second write.
    private async Task<bool> WriteAsync(int runId, int claim, string runSql, object[] runValues, (string Sql, object[] Values) attempt, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await AssistantDb.ExecuteAsync(connection, transaction, runSql, [runId, claim, .. runValues]).ConfigureAwait(false) == 0) return false;

        await AssistantDb.ExecuteAsync(connection, transaction, attempt.Sql, [runId, .. attempt.Values]).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        live.Changed(LiveTopic.AppSetup(runId));

        return true;
    }

    public async Task<bool> TryCancelAsync(int runId, CancellationToken ct)
    {
        if (await db.ExecuteAsync(CancelSql, [runId], ct).ConfigureAwait(false) == 0) return false;

        live.Changed(LiveTopic.AppSetup(runId));

        return true;
    }

    public Task<List<int>> WakeByTaskAsync(int taskId, CancellationToken ct) => WakeAsync($"{WakeSql} AND a.task_id = $1 RETURNING r.id", [taskId], ct);

    public Task<List<int>> WakeAllAsync(CancellationToken ct) => WakeAsync($"{WakeSql} RETURNING r.id", [], ct);

    private Task<List<int>> WakeAsync(string sql, object[] values, CancellationToken ct) => db.QueryAsync(sql, values, r => r.GetInt32(0), ct);

    public async Task EndInterruptedAsync(int maxFailures, CancellationToken ct)
    {
        var ended = await db.QueryAsync(EndInterruptedSql, [maxFailures, AppSetupResultCodes.Interrupted], r => r.GetInt32(0), ct).ConfigureAwait(false);

        foreach (var runId in ended) live.Changed(LiveTopic.AppSetup(runId));
    }

    public Task<List<int>> FindDueAsync(int limit, CancellationToken ct) => db.QueryAsync(DueSql, [limit], r => r.GetInt32(0), ct);

    public Task<List<int>> FindSpacesWithFinishedAsync(CancellationToken ct) => db.QueryAsync(SpacesWithFinishedSql, [], r => r.GetInt32(0), ct);

    public Task<int> DeleteFinishedAsync(int spaceId, TimeSpan keep, int batch, CancellationToken ct) => DeleteAsync(DeleteFinishedSql, [spaceId, keep.TotalSeconds, batch], ct);

    public Task<int> DeleteAllButLastAsync(int spaceId, int keep, int batch, CancellationToken ct) => DeleteAsync(DeleteAllButLastSql, [spaceId, keep, batch], ct);

    private async Task<int> DeleteAsync(string sql, object[] values, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var isAlone = (await AssistantDb.QueryAsync(connection, transaction, TryLockCleanUpSql, [], r => r.GetBoolean(0), ct).ConfigureAwait(false)).Single();

        if (!isAlone) return 0;

        var deleted = await AssistantDb.ExecuteAsync(connection, transaction, sql, values).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return deleted;
    }
}
