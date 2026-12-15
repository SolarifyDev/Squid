using System.Text.Json;
using Npgsql;
using Squid.Core.Settings.Idempotency;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// The plan tokens taken by an apply. A token is taken once, with the state of the resources its plan names at that moment; while an apply runs
/// it holds the token's lock, so a second apply of the same token cannot run beside it. Once the apply finishes (or dies and its lock expires)
/// the token may be taken again, which resumes the plan. Holding and finishing are compare-and-set on the lock the apply took: an apply that
/// lost the lock to a resumer never touches the token again. Every write commits at once on a connection of its own.
/// </summary>
public interface IAppliedPlans : IScopedDependency
{
    /// <summary>What an earlier apply of the token left: the state it took the token with and the operations that completed since; null when the token was never taken.</summary>
    Task<AppliedPlan> FindAsync(PlanTokenPayload token, CancellationToken ct);

    /// <summary>
    /// Takes the token for the first time, recording <paramref name="state"/>; answers the lock taken, or null when another apply took it first. A pending
    /// approval of the plan (left by the refusal this take answers) is closed in the same transaction, so a plan confirmed by the caller's own fields never stays pending.
    /// </summary>
    Task<DateTime?> TryTakeAsync(PlanTokenPayload token, IReadOnlyList<StampedResource> state, CancellationToken ct);

    /// <summary>
    /// Takes the token for the first time on a person's approval: consuming the approval and taking the token are one transaction, so either both happen
    /// or neither does (an approval is never spent on a take that lost the lock, and a take never happens without its approval).
    /// </summary>
    Task<ApprovedTakeResult> TryTakeApprovedAsync(PlanTokenPayload token, IReadOnlyList<StampedResource> state, CancellationToken ct);

    /// <summary>Takes a token an earlier apply took, once that apply finished or its lock expired; answers the lock taken, or null while it holds the lock.</summary>
    Task<DateTime?> TryResumeAsync(PlanTokenPayload token, CancellationToken ct);

    /// <summary>Extends the lock <paramref name="held"/>, so a plan longer than the lock is not taken over while it runs; answers the new lock, or null when another apply took the token over.</summary>
    Task<DateTime?> HoldAsync(PlanTokenPayload token, DateTime held, CancellationToken ct);

    /// <summary>Lets go of the lock <paramref name="held"/>: the apply finished, whatever its outcome. False when another apply took the token over.</summary>
    Task<bool> FinishAsync(PlanTokenPayload token, DateTime held, CancellationToken ct);
}

/// <summary>Why <see cref="IAppliedPlans.TryTakeApprovedAsync"/> did or did not take the token.</summary>
public enum ApprovedTake
{
    /// <summary>The approval was consumed and the token taken.</summary>
    Taken,

    /// <summary>No approved, unexpired approval of this plan and user was there to consume (another apply consumed it first, or it was never approved); nothing changed.</summary>
    ApprovalGone,

    /// <summary>Another apply took the token first; the approval was left approved.</summary>
    LockHeld
}

/// <summary>The outcome of <see cref="IAppliedPlans.TryTakeApprovedAsync"/>; <see cref="Lock"/> is the lock taken, set only when <see cref="Outcome"/> is <see cref="ApprovedTake.Taken"/>.</summary>
public sealed record ApprovedTakeResult(ApprovedTake Outcome, DateTime? Lock = null);

/// <summary>An earlier apply of a plan token: the state of the named resources when the token was first taken, and the indexes of the operations whose own idempotency record completed.</summary>
public sealed record AppliedPlan(IReadOnlyList<StampedResource> TakenState, IReadOnlySet<int> CompletedOperations);

/// <summary>
/// <see cref="IAppliedPlans"/> as rows of <c>idempotency_record</c> under the message type <see cref="MessageType"/>, keyed by the token's id:
/// in progress with a lock (<see cref="IdempotencySetting.LockTimeout"/>) while an apply runs, completed once it finished; the state the token
/// was taken with is kept in its response column. Its unique scope (user, API key, space, message type, key) makes taking atomic, and since a
/// token binds its user, key and space, one id always lands on one row. An operation counts as completed when its own record (keyed
/// <c>plan:&lt;id&gt;:&lt;index&gt;</c>) did. The table's purge forgets a token after the idempotency retention (24 hours), long after the
/// token's own lifetime (15 minutes) has ended, so a forgotten token can never be applied again. The ledger needs no table of its own; only the approved take also writes <c>plan_approval</c>.
/// </summary>
public sealed class PostgresAppliedPlans(SquidDbContext db, IdempotencySetting setting) : IAppliedPlans
{
    /// <summary>Not a CLR type name (those never hold ':'), so it cannot share a row with a command's own key.</summary>
    public const string MessageType = "squid:plan-applied";

    private const string Scope = "user_id = $1 AND api_key_id = $2 AND space_id = $3 AND message_type = $4 AND idempotency_key = $5";

    private const string FindSql = $"SELECT response_json::text FROM idempotency_record WHERE {Scope}";

    private const string CompletedSql = "SELECT idempotency_key FROM idempotency_record WHERE user_id = $1 AND api_key_id = $2 AND starts_with(idempotency_key, $3) AND status = $4";

    private const string TakeSql = """
        INSERT INTO idempotency_record (user_id, api_key_id, space_id, message_type, idempotency_key, request_hash, status, locked_until, response_json, created_date)
        VALUES ($1, $2, $3, $4, $5, $6, $7, now() + $8, $9::jsonb, now())
        ON CONFLICT ON CONSTRAINT ux_idempotency_record_scope DO NOTHING
        RETURNING locked_until
        """;

    // Compare-and-set: of several applies finding the same finished or dead apply, exactly one resumes it.
    private const string ResumeSql = $"UPDATE idempotency_record SET status = $7, locked_until = now() + $8, completed_date = NULL WHERE {Scope} AND request_hash = $6 AND (status = $9 OR locked_until < now()) RETURNING locked_until";

    private const string HoldSql = $"UPDATE idempotency_record SET locked_until = now() + $8 WHERE {Scope} AND request_hash = $6 AND status = $7 AND locked_until = $9 RETURNING locked_until";

    private const string FinishSql = $"UPDATE idempotency_record SET status = $8, locked_until = now(), completed_date = now() WHERE {Scope} AND request_hash = $6 AND status = $7 AND locked_until = $9 RETURNING id";

    // Compare-and-set: of several applies racing on one approval, exactly one consumes it.
    private const string ConsumeApprovalSql = "UPDATE plan_approval SET status = $3, consumed_at = now() WHERE plan_id = $1 AND user_id = $2 AND status = $4 AND expires_at > now() RETURNING id";

    // The refusal this take answers left a pending row; the plan is applied now, so nobody has anything left to decide (an approved or rejected row is the person's word and stays).
    private const string ClosePendingApprovalSql = "UPDATE plan_approval SET status = $3, consumed_at = now() WHERE plan_id = $1 AND user_id = $2 AND status = $4";

    private static readonly short InProgress = (short)IdempotencyRecordStatus.InProgress;

    private static readonly short Completed = (short)IdempotencyRecordStatus.Completed;

    public async Task<AppliedPlan> FindAsync(PlanTokenPayload token, CancellationToken ct)
    {
        var rows = await QueryAsync(FindSql, Values(token).Take(5), ct).ConfigureAwait(false);

        if (rows.Count == 0) return null;

        var completed = await QueryAsync(CompletedSql, [token.UserId, token.ApiKeyId ?? 0, PlanService.OperationIdempotencyKey(token.Id, 0)[..^1], Completed], ct).ConfigureAwait(false);

        return new AppliedPlan(rows[0] == null ? [] : JsonSerializer.Deserialize<List<StampedResource>>(rows[0]), completed.Select(IndexOf).ToHashSet());
    }

    public async Task<DateTime?> TryTakeAsync(PlanTokenPayload token, IReadOnlyList<StampedResource> state, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The approval row first, then the token record: the order TryTakeApprovedAsync takes them in, so two takes of one plan can never wait on each other.
        await ScalarAsync(connection, transaction, ClosePendingApprovalSql, [token.Id, token.UserId, (short)PlanApprovalStatus.Consumed, (short)PlanApprovalStatus.Pending], ct).ConfigureAwait(false);

        var taken = await ScalarAsync(connection, transaction, TakeSql, Values(token).Append(JsonSerializer.Serialize(state)), ct).ConfigureAwait(false) as DateTime?;

        if (taken == null) return await RollBackTakeAsync(transaction).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return taken;
    }

    private static async Task<DateTime?> RollBackTakeAsync(NpgsqlTransaction transaction)
    {
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        return null;
    }

    public async Task<ApprovedTakeResult> TryTakeApprovedAsync(PlanTokenPayload token, IReadOnlyList<StampedResource> state, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        var consumed = await ScalarAsync(connection, transaction, ConsumeApprovalSql, [token.Id, token.UserId, (short)PlanApprovalStatus.Consumed, (short)PlanApprovalStatus.Approved], ct).ConfigureAwait(false);

        if (consumed == null) return await RollBackAsync(transaction, ApprovedTake.ApprovalGone).ConfigureAwait(false);

        var taken = await ScalarAsync(connection, transaction, TakeSql, Values(token).Append(JsonSerializer.Serialize(state)), ct).ConfigureAwait(false) as DateTime?;

        if (taken == null) return await RollBackAsync(transaction, ApprovedTake.LockHeld).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return new ApprovedTakeResult(ApprovedTake.Taken, taken);
    }

    public async Task<DateTime?> TryResumeAsync(PlanTokenPayload token, CancellationToken ct) => await ScalarAsync(ResumeSql, Values(token).Append(Completed), ct).ConfigureAwait(false) as DateTime?;

    public async Task<DateTime?> HoldAsync(PlanTokenPayload token, DateTime held, CancellationToken ct) => await ScalarAsync(HoldSql, Values(token).Append(held), ct).ConfigureAwait(false) as DateTime?;

    public async Task<bool> FinishAsync(PlanTokenPayload token, DateTime held, CancellationToken ct) => await ScalarAsync(FinishSql, Values(token).Take(7).Append(Completed).Append(held), ct).ConfigureAwait(false) != null;

    private IEnumerable<object> Values(PlanTokenPayload token) => [token.UserId, token.ApiKeyId ?? 0, token.SpaceId, MessageType, token.Id, token.RequestHash, InProgress, setting.LockTimeout];

    private static int IndexOf(string key) => int.Parse(key[(key.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<ApprovedTakeResult> RollBackAsync(NpgsqlTransaction transaction, ApprovedTake outcome)
    {
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        return new ApprovedTakeResult(outcome);
    }

    private static async Task<object> ScalarAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, IEnumerable<object> values, CancellationToken ct)
    {
        await using var command = Command(connection, sql, values);

        command.Transaction = transaction;

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private async Task<object> ScalarAsync(string sql, IEnumerable<object> values, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, sql, values);

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<string>> QueryAsync(string sql, IEnumerable<object> values, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();

        while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add(reader.IsDBNull(0) ? null : reader.GetString(0));

        return rows;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, IEnumerable<object> values)
    {
        var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });

        return command;
    }
}
