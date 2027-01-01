using Npgsql;
using Squid.Core.Services.Assistant.Conversations;

namespace Squid.Core.Services.Apps.Sources;

/// <summary>The access token a run reads its repository with, encrypted. <paramref name="IsGiven"/>: with the run itself, not remembered from an earlier one.</summary>
public sealed record AppSourceToken(string Protected, bool IsGiven);

/// <summary>The writes of <c>app_source</c>. A run names its claim, as in <c>IAppSetupStore</c>.</summary>
public interface IAppSourceStore : ISingletonDependency
{
    /// <summary>The token the run was given, else the one remembered for this very repository: of the run's app, or of a publish by the same person that made no app yet.</summary>
    /// <returns>No token when there is none; not held for a claim that no longer holds the run.</returns>
    Task<(bool IsHeld, AppSourceToken Token)> FindTokenAsync(int runId, int claim, string repository, CancellationToken ct);

    /// <summary>The host accepted the token the run was given, though nothing could be published from the address: the token is kept, the address is not.</summary>
    Task<AppSourceTokenChange> KeepTokenAsync(int runId, int claim, string repository, CancellationToken ct);

    /// <summary>The host refused this remembered token. It is kept: a host can be wrong for a while.</summary>
    Task MarkRefusedAsync(string protectedToken, CancellationToken ct);

    /// <returns>Whether there was one, kept or with an open run.</returns>
    Task<bool> RemoveTokenAsync(int spaceId, int projectId, CancellationToken ct);

    /// <summary>Empties the token of every run that is over. A run empties its own when it ends, but one that a server without tokens ended, during an upgrade, still holds it.</summary>
    Task EmptyFinishedAsync(CancellationToken ct);

    /// <summary>Deletes what publishes left that made no app.</summary>
    Task DeleteUnusedAsync(TimeSpan after, CancellationToken ct);
}

public sealed class AppSourceStore(AssistantDb db) : IAppSourceStore
{
    private const string Held = "r.id = $1 AND r.claim = $2 AND r.status = 'Running'";

    private const string FindTokenSql = $"""
        SELECT r.protected_access_token, s.protected_access_token FROM app_setup_run r
        LEFT JOIN app_source s ON s.space_id = r.space_id AND lower(s.package_id) = lower(r.package_id) AND s.repository = $3 AND (s.project_id = r.project_id OR (s.project_id IS NULL AND s.user_id = r.user_id))
        WHERE {Held}
        """;

    private const string LockHeldSql = $"SELECT r.id FROM app_setup_run r WHERE {Held} FOR UPDATE";

    /// <summary>The token of the row stays: it is for this repository, and the run gave no other. Until there is an app it is only the person's own.</summary>
    private const string Stays = "(s.repository = EXCLUDED.repository AND (s.project_id IS NOT NULL OR s.user_id = EXCLUDED.user_id) AND COALESCE(EXCLUDED.protected_access_token, s.protected_access_token) IS NOT DISTINCT FROM s.protected_access_token)";

    /// <summary>
    /// The run's repository and token become those of its package. While nothing was published ($4 false), an app that has another repository keeps that one and its token. An app that is being deleted gets nothing.
    /// Answers whether the app had a token before, whether it has one now, and whether that is another one.
    /// </summary>
    private const string KeepSql = $"""
        WITH before AS (
            SELECT s.project_id, s.protected_access_token AS token FROM app_source s JOIN app_setup_run r ON r.id = $1 AND s.space_id = r.space_id AND lower(s.package_id) = lower(r.package_id)),
        kept AS (
            INSERT INTO app_source AS s (space_id, package_id, project_id, address, repository, protected_access_token, user_id, access_token_date)
            SELECT r.space_id, r.package_id, r.project_id, $2::text, $3, r.protected_access_token, r.user_id, CASE WHEN r.protected_access_token IS NOT NULL THEN now() END
            FROM app_setup_run r JOIN space ON space.id = r.space_id LEFT JOIN project p ON p.id = r.project_id
            WHERE r.id = $1 AND (r.project_id IS NULL OR p.id IS NOT NULL)
            ON CONFLICT (space_id, lower(package_id)) DO UPDATE SET
                project_id = COALESCE(EXCLUDED.project_id, s.project_id),
                address = COALESCE(EXCLUDED.address, CASE WHEN s.repository = EXCLUDED.repository THEN s.address END),
                repository = EXCLUDED.repository,
                protected_access_token = CASE WHEN {Stays} THEN s.protected_access_token ELSE EXCLUDED.protected_access_token END,
                user_id = CASE WHEN {Stays} THEN s.user_id ELSE EXCLUDED.user_id END,
                access_token_date = CASE WHEN {Stays} THEN s.access_token_date ELSE EXCLUDED.access_token_date END,
                access_token_refused_date = NULL,
                updated_date = now()
            WHERE (s.project_id IS NULL OR s.project_id = EXCLUDED.project_id) AND ($4 OR s.project_id IS NULL OR s.repository = EXCLUDED.repository)
            RETURNING s.project_id, s.protected_access_token AS token)
        SELECT before.project_id IS NOT NULL AND before.token IS NOT NULL, kept.token IS NOT NULL, before.project_id IS NULL OR before.token IS DISTINCT FROM kept.token
        FROM kept LEFT JOIN before ON true WHERE kept.project_id IS NOT NULL
        """;

    private const string MarkRefusedSql = "UPDATE app_source SET access_token_refused_date = COALESCE(access_token_refused_date, now()) WHERE protected_access_token = $1";

    private const string RemoveTokenSql = """
        WITH kept AS (
            UPDATE app_source SET protected_access_token = NULL, access_token_date = NULL, access_token_refused_date = NULL, updated_date = now()
            WHERE space_id = $1 AND project_id = $2 AND protected_access_token IS NOT NULL RETURNING id),
        given AS (UPDATE app_setup_run SET protected_access_token = NULL WHERE space_id = $1 AND project_id = $2 AND protected_access_token IS NOT NULL RETURNING id)
        SELECT id FROM kept UNION ALL SELECT id FROM given
        """;

    private const string EmptyFinishedSql = "UPDATE app_setup_run SET protected_access_token = NULL WHERE finished_date IS NOT NULL AND protected_access_token IS NOT NULL";

    private const string DeleteUnusedSql = "DELETE FROM app_source WHERE project_id IS NULL AND updated_date < now() - make_interval(secs => $1)";

    public async Task<(bool IsHeld, AppSourceToken Token)> FindTokenAsync(int runId, int claim, string repository, CancellationToken ct)
    {
        var found = await db.QueryAsync(FindTokenSql, [runId, claim, repository], r => (Given: Text(r, 0), Remembered: Text(r, 1)), ct).ConfigureAwait(false);

        if (found.Count == 0) return (false, null);

        var (given, remembered) = found[0];

        return (true, (given ?? remembered) is { } token ? new AppSourceToken(token, given != null) : null);
    }

    public async Task<AppSourceTokenChange> KeepTokenAsync(int runId, int claim, string repository, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var held = await AssistantDb.QueryAsync(connection, transaction, LockHeldSql, [runId, claim], r => r.GetInt32(0), ct).ConfigureAwait(false);

        if (held.Count == 0) return AppSourceTokenChange.None;

        var change = await KeepAsync(transaction, runId, new AppSourcePlace(null, repository), false, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return change;
    }

    /// <summary>In the transaction of a write that holds the run.</summary>
    internal static async Task<AppSourceTokenChange> KeepAsync(NpgsqlTransaction transaction, int runId, AppSourcePlace place, bool isPublished, CancellationToken ct)
    {
        var kept = await AssistantDb.QueryAsync(transaction.Connection, transaction, KeepSql, [runId, place.Address, place.Repository, isPublished], r => (Had: r.GetBoolean(0), Has: r.GetBoolean(1), IsOther: r.GetBoolean(2)), ct).ConfigureAwait(false);

        if (kept.Count == 0 || !kept[0].IsOther) return AppSourceTokenChange.None;
        if (kept[0].Has) return AppSourceTokenChange.Remembered;

        return kept[0].Had ? AppSourceTokenChange.Dropped : AppSourceTokenChange.None;
    }

    public Task MarkRefusedAsync(string protectedToken, CancellationToken ct) => db.ExecuteAsync(MarkRefusedSql, [protectedToken], ct);

    public async Task<bool> RemoveTokenAsync(int spaceId, int projectId, CancellationToken ct) => (await db.QueryAsync(RemoveTokenSql, [spaceId, projectId], r => r.GetInt32(0), ct).ConfigureAwait(false)).Count > 0;

    public Task EmptyFinishedAsync(CancellationToken ct) => db.ExecuteAsync(EmptyFinishedSql, [], ct);

    public Task DeleteUnusedAsync(TimeSpan after, CancellationToken ct) => db.ExecuteAsync(DeleteUnusedSql, [after.TotalSeconds], ct);

    private static string Text(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
}
