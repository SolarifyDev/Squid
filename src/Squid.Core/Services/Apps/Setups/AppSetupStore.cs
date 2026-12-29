using Npgsql;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Sources;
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

    /// <summary>What is open, and how many repositories are being read: by runs, and by requests.</summary>
    private const string CountOpenSql = """
        SELECT count(*) FILTER (WHERE user_id = $2), count(*),
            count(*) FILTER (WHERE user_id = $2 AND step = 'Fetch') + (SELECT count(*) FROM app_source_read WHERE space_id = $1 AND user_id = $2 AND until > now()),
            count(*) FILTER (WHERE step = 'Fetch') + (SELECT count(*) FROM app_source_read WHERE space_id = $1 AND until > now()),
            (SELECT count(*) FROM app_setup_run WHERE step = 'Fetch' AND status IN ('Queued', 'Running', 'Waiting')) + (SELECT count(*) FROM app_source_read WHERE until > now())
        FROM app_setup_run WHERE space_id = $1 AND status IN ('Queued', 'Running', 'Waiting')
        """;

    private const string InsertSql = """
        INSERT INTO app_setup_run (space_id, user_id, api_key_id, sign_in_version, project_id, name, machine_id, package_id, version, container_port, health_path, protected_variables, status, step, seen_project_id, seen_deployment_id, source, package_sha256, max_publishes, approved_until, without_package_scripts, steps, steps_sha256, had_variables, protected_access_token)
        SELECT $1, $2, $3::int, $4::int, $5::int, $6::text, $7::int, $8, $9::text, $10::int, $11::text, $12::text, 'Queued', CASE WHEN $16::text IS NULL THEN 'Prepare' ELSE 'Fetch' END, COALESCE((SELECT max(id) FROM project), 0), COALESCE((SELECT max(id) FROM deployment), 0),
            $16::text::jsonb,
            COALESCE($13::text, (SELECT p.sha256 FROM builtin_package p JOIN external_feed f ON f.id = p.feed_id WHERE f.space_id = $1 AND f.feed_type = 'BuiltIn' AND lower(p.package_id) = lower($8) AND p.version = $9)), $14::int, $15::timestamptz, $17, $18::text, $19::text, $12::text IS NOT NULL, $20::text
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

    private const string KeepFetchedSql = $"UPDATE app_setup_run SET step = 'Prepare', version = $3, package_sha256 = $4, source = $5::text::jsonb WHERE {Held}";

    private const string AccessTokenNotKeptSql = "UPDATE app_setup_run SET source = jsonb_set(source, '{accessNotKept}', 'true') WHERE id = $1 AND protected_access_token IS NOT NULL";

    // Not part of WaitSql: the token goes to the app first.
    private const string ClearAccessTokenSql = "UPDATE app_setup_run SET protected_access_token = NULL WHERE id = $1 AND protected_access_token IS NOT NULL";

    private const string UseCopySql = $"UPDATE app_setup_run SET copied_from = version, version = $3 WHERE {Held} AND copied_from IS NULL";

    /// <summary>
    /// The approval, for every publish after the first: of a file that is known, no more often and no later than approved, and never where environments are protected. The place is that of the run's last deployment, which
    /// is also where the next one goes. A run without an approval has null in these columns, and publishes once.
    /// </summary>
    private const string MayPublishAgain = """
        package_sha256 IS NOT NULL AND approved_until > now()
        AND (SELECT count(*) FROM app_setup_attempt WHERE run_id = $1 AND deployment_id IS NOT NULL) < max_publishes
        AND EXISTS (SELECT 1 FROM deployment d JOIN environment e ON e.id = d.environment_id WHERE d.id = (SELECT max(deployment_id) FROM app_setup_attempt WHERE run_id = $1) AND NOT e.is_protected)
        """;

    private const string BeginPublishSql = $"UPDATE app_setup_run SET step = 'Publish' WHERE {Held} AND (NOT EXISTS (SELECT 1 FROM app_setup_attempt WHERE run_id = $1 AND deployment_id IS NOT NULL) OR ({MayPublishAgain}))";

    /// <summary>Back to the first step, where it can be cancelled like a run that published nothing. What is newer than the deployment that failed is somebody else's.</summary>
    private const string RepairSql = $"""
        UPDATE app_setup_run SET status = 'Queued', step = 'Prepare', container_port = $3, seen_deployment_id = (SELECT max(deployment_id) FROM app_setup_attempt WHERE run_id = $1), result_code = $4, result_detail = $5, failures = 0, lease_owner = NULL, lease_until = NULL
        WHERE {Held} AND step = 'Verify' AND {MayPublishAgain}
        """;

    private const string NextAttemptSql = """
        WITH ended AS (UPDATE app_setup_attempt SET result_code = $2, result_detail = $3, finished_date = now() WHERE run_id = $1 AND finished_date IS NULL RETURNING number)
        INSERT INTO app_setup_attempt (run_id, number, changed, changed_from, changed_to) SELECT $1, number + 1, $4, $5, $6 FROM ended
        """;

    private const string ReadVariablesSql = $"SELECT protected_variables FROM app_setup_run WHERE {Held}";

    private const string AddAttemptSql = "INSERT INTO app_setup_attempt (run_id, number) VALUES ($1, 1) ON CONFLICT (run_id, number) DO NOTHING";

    private const string WaitSql = $"UPDATE app_setup_run SET status = 'Waiting', step = 'Verify', waiting_for = 'deployment', project_id = $3, protected_variables = NULL, failures = 0, lease_owner = NULL, lease_until = NULL WHERE {Held}";

    private const string AttemptDeploymentSql = "UPDATE app_setup_attempt SET deployment_id = $2, task_id = $3 WHERE run_id = $1 AND finished_date IS NULL";

    private const string FinishSql = $"UPDATE app_setup_run SET status = $3, result_code = $4, result_detail = $5, result_reason = $6, result_field = $7, finished_date = now(), protected_variables = NULL, protected_access_token = NULL, waiting_for = NULL, lease_owner = NULL, lease_until = NULL WHERE {Held}";

    private const string FinishAttemptSql = "UPDATE app_setup_attempt SET result_code = $2, result_detail = $3, finished_date = now() WHERE run_id = $1 AND finished_date IS NULL";

    /// <summary>Only before publishing. It asks the run's own row, which <see cref="BeginPublishSql"/> changes, so of a cancellation and a publish that meet, whichever comes second sees the first.</summary>
    private const string CancelSql = """
        WITH ended AS (
            UPDATE app_setup_run SET status = 'Cancelled', result_code = NULL, result_detail = NULL, finished_date = now(), protected_variables = NULL, protected_access_token = NULL, lease_owner = NULL, lease_until = NULL
            WHERE id = $1 AND status IN ('Queued', 'Running') AND step IN ('Fetch', 'Prepare') RETURNING id),
        attempts AS (UPDATE app_setup_attempt a SET finished_date = now() FROM ended WHERE a.run_id = ended.id AND a.finished_date IS NULL)
        SELECT id FROM ended
        """;

    /// <summary>What a run waits for has happened: its task is over or gone, or the app or its space is.</summary>
    private const string WakeSql = """
        UPDATE app_setup_run r SET status = 'Queued', waiting_for = NULL FROM app_setup_attempt a
        WHERE a.run_id = r.id AND a.finished_date IS NULL AND r.status = 'Waiting'
          AND (NOT EXISTS (SELECT 1 FROM server_task t WHERE t.id = a.task_id AND t.state NOT IN ('Success', 'Failed', 'Cancelled', 'TimedOut'))
               OR NOT EXISTS (SELECT 1 FROM project p WHERE p.id = r.project_id) OR NOT EXISTS (SELECT 1 FROM space s WHERE s.id = r.space_id))
        """;

    private const string EndInterruptedSql = """
        WITH ended AS (
            UPDATE app_setup_run SET status = 'Failed', result_code = $2, result_detail = NULL, finished_date = now(), protected_variables = NULL, protected_access_token = NULL, lease_owner = NULL, lease_until = NULL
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

        await EnsureWithinLimitsAsync(connection, transaction, run, limits, ct).ConfigureAwait(false);

        try
        {
            object[] values = [run.SpaceId, run.UserId, run.ApiKeyId, run.SignInVersion, run.ProjectId, run.Name, run.MachineId, run.PackageId, run.Version, run.ContainerPort, run.HealthPath, extras.ProtectedVariables, run.PackageSha256, run.MaxPublishes, run.ApprovedUntil, run.Source, run.WithoutPackageScripts, run.Steps, run.StepsSha256, extras.ProtectedAccessToken];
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

    private sealed record OpenRuns(long Person, long Space, long PersonFetching, long SpaceFetching, long Fetching);

    private static async Task EnsureWithinLimitsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AppSetupRun run, AppSetupLimits limits, CancellationToken ct)
    {
        var open = await CountOpenAsync(connection, transaction, run.SpaceId, run.UserId, ct).ConfigureAwait(false);

        if (open.Person >= limits.PerPerson) throw new AppSetupLimitReachedException(limits.PerPerson, true);
        if (open.Space >= limits.PerSpace) throw new AppSetupLimitReachedException(limits.PerSpace, false);

        if (run.Source != null) EnsureMayFetch(open, limits);
    }

    /// <summary>Asks the limits of reading a repository, for a read that is no run. The lock it takes holds until the transaction ends, so what is added in it is counted.</summary>
    internal static async Task EnsureMayFetchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int spaceId, int userId, AppSetupLimits limits, CancellationToken ct) => EnsureMayFetch(await CountOpenAsync(connection, transaction, spaceId, userId, ct).ConfigureAwait(false), limits);

    private static async Task<OpenRuns> CountOpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int spaceId, int userId, CancellationToken ct)
    {
        await AssistantDb.ExecuteAsync(connection, transaction, LockSpaceSql, spaceId).ConfigureAwait(false);

        return (await AssistantDb.QueryAsync(connection, transaction, CountOpenSql, [spaceId, userId], r => new OpenRuns(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)), ct).ConfigureAwait(false)).Single();
    }

    private static void EnsureMayFetch(OpenRuns open, AppSetupLimits limits)
    {
        if (open.PersonFetching >= limits.FetchingPerPerson) throw new AppSetupFetchLimitReachedException(limits.FetchingPerPerson, $"You are already publishing {limits.FetchingPerPerson} apps whose repositories are still being read. Wait until one of them is read.");
        if (open.SpaceFetching >= limits.FetchingPerSpace) throw new AppSetupFetchLimitReachedException(limits.FetchingPerSpace, $"{limits.FetchingPerSpace} repositories are already being read in this space. Wait until one of them is read.");

        // The lock is the space's, so starts in several spaces at once may pass this one by a few.
        if (open.Fetching >= limits.Fetching) throw new AppSetupFetchLimitReachedException(limits.Fetching, $"Squid is already reading {limits.Fetching} repositories. Try again soon.");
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

    public async Task<AppSourceTokenChange?> KeepFetchedAsync(int runId, int claim, AppSetupFetched fetched, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await AssistantDb.ExecuteAsync(connection, transaction, KeepFetchedSql, runId, claim, fetched.Version, fetched.PackageSha256, fetched.Source).ConfigureAwait(false) == 0) return null;

        var change = await AppSourceStore.KeepAsync(transaction, runId, fetched.Place, isPublished: false, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        live.Changed(LiveTopic.AppSetup(runId));

        return change;
    }

    public async Task<bool> UseCopyAsync(NpgsqlTransaction transaction, int runId, int claim, string version, CancellationToken ct) => await AssistantDb.ExecuteAsync(transaction.Connection, transaction, UseCopySql, runId, claim, version).ConfigureAwait(false) > 0;

    public Task<bool> BeginPublishAsync(int runId, int claim, CancellationToken ct) => WriteAsync(runId, claim, BeginPublishSql, [], (AddAttemptSql, []), ct);

    public async Task<(bool IsHeld, string Value)> ReadVariablesAsync(int runId, int claim, CancellationToken ct)
    {
        var found = await db.QueryAsync(ReadVariablesSql, [runId, claim], r => r.IsDBNull(0) ? null : r.GetString(0), ct).ConfigureAwait(false);

        return (found.Count > 0, found.FirstOrDefault());
    }

    public async Task<AppSourceTokenChange> WaitForDeploymentAsync(int runId, int claim, AppSetupDeployment deployment, CancellationToken ct)
    {
        var change = AppSourceTokenChange.None;

        async Task KeepSourceAsync(NpgsqlTransaction transaction)
        {
            if (deployment.Place == null) return;

            change = await AppSourceStore.KeepAsync(transaction, runId, deployment.Place, isPublished: true, ct).ConfigureAwait(false);

            if (change == AppSourceTokenChange.NotKept) await AssistantDb.ExecuteAsync(transaction.Connection, transaction, AccessTokenNotKeptSql, runId).ConfigureAwait(false);

            await AssistantDb.ExecuteAsync(transaction.Connection, transaction, ClearAccessTokenSql, runId).ConfigureAwait(false);
        }

        if (!await WriteAsync(runId, claim, WaitSql, [deployment.ProjectId], (AttemptDeploymentSql, [deployment.DeploymentId, deployment.TaskId]), ct, KeepSourceAsync).ConfigureAwait(false)) return AppSourceTokenChange.None;

        // A deployment that ended before the run was waiting woke nobody. Asked after the commit, so one of the two sees the other; not on the holder's token, which may end now that nobody holds the run.
        await WakeAsync($"{WakeSql} AND r.id = $1 RETURNING r.id", [runId], CancellationToken.None).ConfigureAwait(false);

        return change;
    }

    public Task<bool> RepairAsync(int runId, int claim, AppSetupRepair repair, CancellationToken ct) =>
        WriteAsync(runId, claim, RepairSql, [repair.ContainerPort, repair.Code, repair.Detail], (NextAttemptSql, [repair.Code, repair.Detail, repair.Changed, repair.From, repair.To]), ct);

    public Task FinishAsync(int runId, int claim, AppSetupOutcome outcome, CancellationToken ct) => WriteAsync(runId, claim, FinishSql, [outcome.Status.ToString(), outcome.Code, outcome.Detail, outcome.Refusal?.Reason, outcome.Refusal?.Field], (FinishAttemptSql, [outcome.Code, outcome.Detail]), ct);

    // The run's row and its attempt together, or neither. The run's row comes first: it is where the claim is checked, and it stays locked for the second write.
    private async Task<bool> WriteAsync(int runId, int claim, string runSql, object[] runValues, (string Sql, object[] Values) attempt, CancellationToken ct, Func<NpgsqlTransaction, Task> also = null)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (await AssistantDb.ExecuteAsync(connection, transaction, runSql, [runId, claim, .. runValues]).ConfigureAwait(false) == 0) return false;

        await AssistantDb.ExecuteAsync(connection, transaction, attempt.Sql, [runId, .. attempt.Values]).ConfigureAwait(false);

        if (also != null) await also(transaction).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        live.Changed(LiveTopic.AppSetup(runId));

        return true;
    }

    public async Task<bool> TryCancelAsync(int runId, CancellationToken ct)
    {
        if ((await db.QueryAsync(CancelSql, [runId], r => r.GetInt32(0), ct).ConfigureAwait(false)).Count == 0) return false;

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
