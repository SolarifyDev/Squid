using System.Text.Json;
using Npgsql;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>The writes of the questions about packages. Every write of a holder names its claim, and changes nothing once the question is over or somebody else's.</summary>
internal interface IPackageAdviceStore : IScopedDependency
{
    /// <summary>The question that is open for this file or this failed publish, or was answered for it by the same model (of a publish: about the same text); otherwise a new one. Throws <c>PackageAdviceLimitReachedException</c>.</summary>
    Task<(int Id, bool IsNew)> AskAsync(PackageAdvice advice, PackageAdviceSetting limits, CancellationToken ct);

    Task<int?> ClaimAsync(int id, string owner, PackageAdviceSetting setting, CancellationToken ct);

    /// <summary>False when the question is not the holder's any more, a cancelled one included.</summary>
    Task<bool> RenewAsync(int id, int claim, TimeSpan lease, CancellationToken ct);

    /// <summary>Lets another server have it at once. Only a failure counts.</summary>
    Task ReleaseAsync(int id, int claim, bool failed);

    Task AddSpentAsync(int id, int claim, ModelUsage usage, CancellationToken ct);

    Task CompleteAsync(int id, int claim, AdviceAnswer answer, CancellationToken ct);

    Task FailAsync(int id, int claim, string code, CancellationToken ct);

    Task CancelAsync(int builtinPackageId, CancellationToken ct);

    /// <summary>The question about this failed publish.</summary>
    Task CancelOfTaskAsync(int serverTaskId, CancellationToken ct);

    Task EndInterruptedAsync(int maxFailures, CancellationToken ct);

    Task<List<int>> FindDueAsync(int limit, CancellationToken ct);

    Task DeleteFailedAsync(TimeSpan keep, CancellationToken ct);
}

internal sealed class PackageAdviceStore(AssistantDb db, ILiveSignal live) : IPackageAdviceStore
{
    /// <summary>One for all spaces, since one limit is for all of them. It is held for a few statements, once per click.</summary>
    private const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('package_advice'), 0)";

    private const string FindReusableSql = """
        SELECT id FROM package_advice WHERE builtin_package_id = $1 AND package_sha256 = $2 AND server_task_id IS NOT DISTINCT FROM $6::int
          AND (status IN ('Waiting', 'Running') OR (status = 'Done' AND provider = $3 AND model = $4 AND prompt_version = $5 AND text_sha256 IS NOT DISTINCT FROM $7::text))
        ORDER BY finished_date IS NULL DESC, id DESC LIMIT 1
        """;

    private const string CountSql = """
        SELECT count(*) FILTER (WHERE created_date > now() - interval '1 hour' AND user_id = $2), count(*) FILTER (WHERE created_date > now() - interval '1 hour'), count(*) FILTER (WHERE status IN ('Waiting', 'Running')),
          (SELECT count(*) FROM package_advice WHERE status IN ('Waiting', 'Running'))
        FROM package_advice WHERE space_id = $1 AND (created_date > now() - interval '1 hour' OR status IN ('Waiting', 'Running'))
        """;

    private const string InsertSql = """
        INSERT INTO package_advice (space_id, builtin_package_id, package_sha256, user_id, api_key_id, sign_in_version, project_id, provider, model, prompt_version, server_task_id, text_sha256, status)
        VALUES ($1, $2, $3, $4, $5::int, $6::int, $7::int, $8, $9, $10, $11::int, $12::text, 'Waiting') RETURNING id
        """;

    private const string ClaimSql = """
        UPDATE package_advice SET status = 'Running', claim = claim + 1, failures = failures + CASE WHEN status = 'Running' THEN 1 ELSE 0 END, lease_owner = $2, lease_until = now() + make_interval(secs => $3)
        WHERE id = (SELECT id FROM package_advice WHERE id = $1 AND ((status = 'Waiting' AND failures < $4) OR (status = 'Running' AND lease_until < now() AND failures + 1 < $4)) FOR UPDATE SKIP LOCKED)
        RETURNING claim
        """;

    /// <summary>The fence: what every write of a holder asks.</summary>
    private const string Held = "id = $1 AND claim = $2 AND status = 'Running'";

    private const string RenewSql = $"UPDATE package_advice SET lease_until = now() + make_interval(secs => $3) WHERE {Held}";

    private const string ReleaseSql = $"UPDATE package_advice SET status = 'Waiting', lease_owner = NULL, lease_until = NULL, failures = failures + $3 WHERE {Held}";

    private const string AddSpentSql = $"UPDATE package_advice SET input_tokens = input_tokens + $3, output_tokens = output_tokens + $4 WHERE id = $1 AND claim >= $2";

    private const string CompleteSql = $"UPDATE package_advice SET status = 'Done', proposals = $3::jsonb, files_read = $4::jsonb, explanation = $5::jsonb, finished_date = now(), lease_owner = NULL, lease_until = NULL WHERE {Held}";

    private const string EndedSql = "status = 'Failed', finished_date = now(), lease_owner = NULL, lease_until = NULL";

    private const string FailSql = $"UPDATE package_advice SET {EndedSql}, result_code = $3 WHERE {Held}";

    private const string CancelSql = $"UPDATE package_advice SET {EndedSql}, result_code = $2 WHERE builtin_package_id = $1 AND server_task_id IS NULL AND status IN ('Waiting', 'Running') RETURNING id";

    private const string CancelOfTaskSql = $"UPDATE package_advice SET {EndedSql}, result_code = $2 WHERE server_task_id = $1 AND status IN ('Waiting', 'Running') RETURNING id";

    private const string EndInterruptedSql = $"UPDATE package_advice SET {EndedSql}, result_code = $2 WHERE (status = 'Waiting' AND failures >= $1) OR (status = 'Running' AND lease_until < now() AND failures + 1 >= $1) RETURNING id";

    private const string DueSql = "SELECT id FROM package_advice WHERE status = 'Waiting' OR (status = 'Running' AND lease_until < now()) ORDER BY id LIMIT $1";

    private const string DeleteFailedSql = "DELETE FROM package_advice WHERE status = 'Failed' AND finished_date < now() - make_interval(secs => $1)";

    public async Task<(int Id, bool IsNew)> AskAsync(PackageAdvice advice, PackageAdviceSetting limits, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await AssistantDb.ExecuteAsync(connection, transaction, LockSql).ConfigureAwait(false);

        var there = await AssistantDb.QueryAsync(connection, transaction, FindReusableSql, [advice.BuiltinPackageId, advice.PackageSha256, advice.Provider, advice.Model, advice.PromptVersion, advice.ServerTaskId, advice.TextSha256], r => r.GetInt32(0), ct).ConfigureAwait(false);

        if (there.Count > 0) return (there[0], false);

        await EnsureWithinLimitsAsync(connection, transaction, advice, limits, ct).ConfigureAwait(false);

        object[] values = [advice.SpaceId, advice.BuiltinPackageId, advice.PackageSha256, advice.UserId, advice.ApiKeyId, advice.SignInVersion, advice.ProjectId, advice.Provider, advice.Model, advice.PromptVersion, advice.ServerTaskId, advice.TextSha256];
        var ids = await AssistantDb.QueryAsync(connection, transaction, InsertSql, values, r => r.GetInt32(0), ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return (ids.Single(), true);
    }

    private static async Task EnsureWithinLimitsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PackageAdvice advice, PackageAdviceSetting limits, CancellationToken ct)
    {
        var asked = (await AssistantDb.QueryAsync(connection, transaction, CountSql, [advice.SpaceId, advice.UserId], r => (Person: r.GetInt64(0), Space: r.GetInt64(1), Open: r.GetInt64(2), OpenEverywhere: r.GetInt64(3)), ct).ConfigureAwait(false)).Single();

        if (asked.Person >= limits.MaxPerPersonAndHour) throw PackageAdviceLimitReachedException.OfThePerson(limits.MaxPerPersonAndHour);
        if (asked.Space >= limits.MaxPerSpaceAndHour) throw PackageAdviceLimitReachedException.OfTheSpace(limits.MaxPerSpaceAndHour);
        if (asked.Open >= limits.MaxOpenPerSpace) throw PackageAdviceLimitReachedException.Open(limits.MaxOpenPerSpace);
        if (asked.OpenEverywhere >= limits.MaxOpen) throw PackageAdviceLimitReachedException.OpenEverywhere(limits.MaxOpen);
    }

    public async Task<int?> ClaimAsync(int id, string owner, PackageAdviceSetting setting, CancellationToken ct)
    {
        var claims = await db.QueryAsync(ClaimSql, [id, owner, setting.Lease.TotalSeconds, setting.MaxFailures], r => r.GetInt32(0), ct).ConfigureAwait(false);

        if (claims.Count == 0) return null;

        live.Changed(LiveTopic.PackageAdvice(id));

        return claims[0];
    }

    public async Task<bool> RenewAsync(int id, int claim, TimeSpan lease, CancellationToken ct) => await db.ExecuteAsync(RenewSql, [id, claim, lease.TotalSeconds], ct).ConfigureAwait(false) > 0;

    // Not stopped with the server that lets go.
    public Task ReleaseAsync(int id, int claim, bool failed) => db.ExecuteAsync(ReleaseSql, [id, claim, failed ? 1 : 0], CancellationToken.None);

    // Not fenced by the state: what a cancelled call cost was still spent.
    public Task AddSpentAsync(int id, int claim, ModelUsage usage, CancellationToken ct) => db.ExecuteAsync(AddSpentSql, [id, claim, usage.InputTokens, usage.OutputTokens], ct);

    public Task CompleteAsync(int id, int claim, AdviceAnswer answer, CancellationToken ct)
    {
        var proposals = answer.Proposals.Select((p, i) => p with { Id = $"{id}-{i + 1}" });

        return EndAsync(id, CompleteSql, [id, claim, JsonSerializer.Serialize(proposals), JsonSerializer.Serialize(answer.Files), answer.Explanation == null ? null : JsonSerializer.Serialize(answer.Explanation)], ct);
    }

    public Task FailAsync(int id, int claim, string code, CancellationToken ct) => EndAsync(id, FailSql, [id, claim, code], ct);

    private async Task EndAsync(int id, string sql, object[] values, CancellationToken ct)
    {
        if (await db.ExecuteAsync(sql, values, ct).ConfigureAwait(false) > 0) live.Changed(LiveTopic.PackageAdvice(id));
    }

    public Task CancelAsync(int builtinPackageId, CancellationToken ct) => EndManyAsync(CancelSql, [builtinPackageId, PackageAdviceResultCodes.Cancelled], ct);

    public Task CancelOfTaskAsync(int serverTaskId, CancellationToken ct) => EndManyAsync(CancelOfTaskSql, [serverTaskId, PackageAdviceResultCodes.Cancelled], ct);

    public Task EndInterruptedAsync(int maxFailures, CancellationToken ct) => EndManyAsync(EndInterruptedSql, [maxFailures, PackageAdviceResultCodes.Stopped], ct);

    private async Task EndManyAsync(string sql, object[] values, CancellationToken ct)
    {
        foreach (var id in await db.QueryAsync(sql, values, r => r.GetInt32(0), ct).ConfigureAwait(false)) live.Changed(LiveTopic.PackageAdvice(id));
    }

    public Task<List<int>> FindDueAsync(int limit, CancellationToken ct) => db.QueryAsync(DueSql, [limit], r => r.GetInt32(0), ct);

    public Task DeleteFailedAsync(TimeSpan keep, CancellationToken ct) => db.ExecuteAsync(DeleteFailedSql, [keep.TotalSeconds], ct);
}
