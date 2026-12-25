using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Secrets;
using Squid.Core.Services.Events;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Secrets;
using Squid.Message.Enums.Events;
using Squid.Message.Enums.Secrets;
using Squid.Message.Models.Events;
using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Secrets;

public sealed class SecretSlotService(IRepository repository, SquidDbContext db, IAtRestSecretProtector protector, SecretSlotSetting setting, IEventService events) : ISecretSlotService
{
    /// <summary>The KDF scope slot values are encrypted under: their own, so no other at-rest secret decrypts as one.</summary>
    public const int KdfScope = -1005;

    public const int MaxLabelLength = 200;

    public const int MaxPurposeLength = 1000;

    public const int MaxTargetLength = 1000;

    /// <summary>The prefix of the id a generated value is kept under; a slot a person fills never has it.</summary>
    public const string GeneratedIdPrefix = "gen-";

    private static readonly TimeSpan PendingPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The first key of the advisory lock a person's asks are counted under (the second is their user id).</summary>
    public const int AdvisoryLockClass = 0x5EC5107;

    private const string LockPersonSql = "SELECT pg_advisory_xact_lock($1, $2)";

    private const string CountPendingSql = "SELECT count(*) FILTER (WHERE api_key_id = $2), count(*) FROM secret_slot WHERE user_id = $1 AND state = 1 AND expires_at > now()";

    private const string InsertAskedSql = "INSERT INTO secret_slot (id, space_id, user_id, api_key_id, label, purpose, state, created_date, expires_at, target_message, target_field, target_route_values, target_body_digest, target_description) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)";

    private const string InsertGeneratedSql = "INSERT INTO secret_slot (id, space_id, user_id, api_key_id, label, state, encrypted_value, created_date, expires_at, consumed_date, consumed_by_plan_id, target_message, target_field, target_route_values, target_body_digest, target_description) VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, {7}, {9}, {10}, {11}, {12}, {13}, {14}) ON CONFLICT (id) DO NOTHING";

    /// <summary>
    /// The id the value generated for <paramref name="field"/> of operation <paramref name="operationIndex"/> of plan <paramref name="planId"/> is
    /// kept under.
    /// </summary>
    public static string GeneratedId(string planId, int operationIndex, string field) => GeneratedIdPrefix + WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes($"{planId}\n{operationIndex}\n{field}")));

    // Committed at once, on a connection of its own: a plan preview is a read, so nothing else would save the slot it asks for. The count and the
    // insert run under a transaction-scoped advisory lock on the person, so two previews at once cannot both slip under the limits.
    public async Task<SecretSlotDto> AskAsync(SecretSlotCaller caller, SecretSlotAsk ask, CancellationToken ct)
    {
        var slot = NewSlot(caller, ask, DateTimeOffset.UtcNow);

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await LockPersonAsync(connection, caller.UserId, ct).ConfigureAwait(false);
        await EnsureUnderPendingLimitsAsync(connection, caller, ct).ConfigureAwait(false);
        await InsertAsync(connection, slot, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return ToDto(slot);
    }

    public async Task<SecretSlotDto> GetAsync(string slotId, int userId, CancellationToken ct) => ToDto(await LoadOwnedAsync(slotId, userId, ct).ConfigureAwait(false));

    public async Task<SecretSlotDto> FindAsync(SecretSlotUse use, CancellationToken ct)
    {
        var slot = await repository.QueryNoTracking<SecretSlot>(s => s.Id == use.SlotId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return slot != null && IsFor(slot, use) ? ToDto(slot) : null;
    }

    public async Task<bool> IsUsableAsync(SecretSlotUse use, CancellationToken ct)
    {
        var slot = await repository.QueryNoTracking<SecretSlot>(s => s.Id == use.SlotId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return slot != null && IsFor(slot, use) && slot.EncryptedValue != null && (IsFilledNow(slot, DateTimeOffset.UtcNow) || IsTakenBy(slot, use.PlanId));
    }

    // One conditional update, never a save of a row read earlier: a plan that took the slot meanwhile is never undone, its value never replaced.
    private static readonly EncryptionContext SlotContext = new(EncryptionPurposes.SecretSlot, KdfScope);

    // The value lives a full lifetime from when it was entered, so a person who fills it late still leaves the agent time to use it.
    public async Task<SecretSlotDto> SaveValueAsync(string slotId, int userId, string value, CancellationToken ct)
    {
        await LoadOwnedAsync(slotId, userId, ct).ConfigureAwait(false);

        var (now, encrypted) = (DateTimeOffset.UtcNow, protector.Protect(value, SlotContext));
        var expiresAt = now + setting.Lifetime;
        var saved = await repository.ExecuteUpdateAsync<SecretSlot>(s => s.Id == slotId && s.UserId == userId && s.Kind == SecretSlotKind.Fill && s.State != SecretSlotState.Consumed && s.ExpiresAt > now, set => set.SetProperty(s => s.EncryptedValue, encrypted).SetProperty(s => s.State, SecretSlotState.Filled).SetProperty(s => s.FilledDate, now).SetProperty(s => s.ExpiresAt, expiresAt), ct).ConfigureAwait(false);

        if (saved != 1)
            throw new SecretSlotClosedException(slotId);

        return ToDto(await LoadOwnedAsync(slotId, userId, ct).ConfigureAwait(false));
    }

    public async Task<string> TakeValueAsync(SecretSlotUse use, CancellationToken ct)
    {
        if (!await TryTakeAsync(use, ct).ConfigureAwait(false)) return null;

        var taken = await repository.QueryNoTracking<SecretSlot>(s => s.Id == use.SlotId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return taken?.EncryptedValue == null ? null : protector.Unprotect(taken.EncryptedValue, SlotContext);
    }

    // Insert-if-absent under the plan's own id: the first use makes the value, every later one (a resumed plan) reads the same one back.
    public async Task<string> GenerateValueAsync(SecretSlotUse use, CancellationToken ct)
    {
        await InsertGeneratedAsync(use, ct).ConfigureAwait(false);

        var slot = await repository.QueryNoTracking<SecretSlot>(s => s.Id == use.SlotId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return slot != null && IsFor(slot, use) && IsTakenBy(slot, use.PlanId) && slot.EncryptedValue != null ? protector.Unprotect(slot.EncryptedValue, SlotContext) : null;
    }

    public Task<int> ReleaseValuesAsync(string planId, CancellationToken ct) => repository.ExecuteUpdateAsync<SecretSlot>(s => s.ConsumedByPlanId == planId && s.EncryptedValue != null, set => set.SetProperty(s => s.EncryptedValue, (string)null), ct);

    public async Task WaitWhilePendingAsync(IReadOnlyCollection<string> slotIds, int userId, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (await AnyPendingAsync(slotIds, userId, ct).ConfigureAwait(false) && DateTimeOffset.UtcNow + PendingPollInterval < deadline)
            await Task.Delay(PendingPollInterval, ct).ConfigureAwait(false);
    }

    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var before = DateTimeOffset.UtcNow - setting.PurgeAfterExpiry;

        return await repository.ExecuteDeleteAsync<SecretSlot>(s => s.ExpiresAt < before, ct).ConfigureAwait(false);
    }

    public async Task<SecretSlotDto> KeepForRevealAsync(SecretSlotCaller caller, SecretSlotAsk ask, string value, CancellationToken ct)
    {
        var slot = NewSlot(caller, ask, DateTimeOffset.UtcNow);

        slot.Kind = SecretSlotKind.Reveal;
        slot.State = SecretSlotState.Filled;
        slot.FilledDate = slot.CreatedDate;
        slot.EncryptedValue = protector.Protect(value, SlotContext);

        await repository.InsertAsync(slot, ct).ConfigureAwait(false);

        return ToDto(slot);
    }

    // One conditional update on the very value read: of two reveals at once, only the one that cleared it answers it.
    public async Task<RevealedSecretDto> RevealAsync(string slotId, int userId, CancellationToken ct)
    {
        var slot = await LoadOwnedAsync(slotId, userId, ct).ConfigureAwait(false);

        if (slot.Kind != SecretSlotKind.Reveal)
            throw new SecretSlotNotFoundException(slotId);

        var (now, encrypted) = (DateTimeOffset.UtcNow, slot.EncryptedValue);
        var cleared = encrypted == null ? 0 : await repository.ExecuteUpdateAsync<SecretSlot>(s => s.Id == slotId && s.UserId == userId && s.Kind == SecretSlotKind.Reveal && s.State == SecretSlotState.Filled && s.ExpiresAt > now && s.EncryptedValue == encrypted, set => set.SetProperty(s => s.EncryptedValue, (string)null).SetProperty(s => s.State, SecretSlotState.Consumed).SetProperty(s => s.ConsumedDate, now), ct).ConfigureAwait(false);

        if (cleared != 1)
            throw new SecretRevealClosedException(slotId);

        var shown = ToDto(await LoadOwnedAsync(slotId, userId, ct).ConfigureAwait(false));

        await events.RecordAsync(new RecordEventRequest { Category = EventCategory.SecretRevealedToPerson, SpaceId = shown.SpaceId, References = new DocumentEventReferences { DocumentType = "SecretSlot", Name = $"{shown.Label} ({shown.Target})" } }, ct).ConfigureAwait(false);

        return new RevealedSecretDto { Slot = shown, Value = protector.Unprotect(encrypted, SlotContext) };
    }

    // ── Steps ───────────────────────────────────────────────────────────────

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        return connection;
    }

    private static async Task LockPersonAsync(NpgsqlConnection connection, int userId, CancellationToken ct)
    {
        await using var command = Command(connection, LockPersonSql, AdvisoryLockClass, userId);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // Per key (one agent cannot use up its person's room) and per person (all their keys and sessions together).
    private async Task EnsureUnderPendingLimitsAsync(NpgsqlConnection connection, SecretSlotCaller caller, CancellationToken ct)
    {
        await using var command = Command(connection, CountPendingSql, caller.UserId, caller.ApiKeyId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        await reader.ReadAsync(ct).ConfigureAwait(false);

        if (reader.GetInt64(0) >= setting.MaxPendingPerKey)
            throw new SecretSlotLimitReachedException(setting.MaxPendingPerKey);

        if (reader.GetInt64(1) >= setting.MaxPendingPerUser)
            throw new SecretSlotLimitReachedException(setting.MaxPendingPerUser);
    }

    private static async Task InsertAsync(NpgsqlConnection connection, SecretSlot slot, CancellationToken ct)
    {
        await using var command = Command(connection, InsertAskedSql, slot.Id, slot.SpaceId, slot.UserId, slot.ApiKeyId, slot.Label, (object)slot.Purpose ?? DBNull.Value, (short)slot.State, slot.CreatedDate, slot.ExpiresAt, slot.TargetMessage, slot.TargetField, slot.TargetRouteValues, slot.TargetBodyDigest, slot.TargetDescription);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);

        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });

        return command;
    }

    private SecretSlot NewSlot(SecretSlotCaller caller, SecretSlotAsk ask, DateTimeOffset now) => new()
    {
        Id = NewId(),
        SpaceId = ask.SpaceId,
        UserId = caller.UserId,
        ApiKeyId = caller.ApiKeyId,
        Label = Clip(ask.Label, MaxLabelLength),
        Purpose = Clip(ask.Purpose, MaxPurposeLength),
        State = SecretSlotState.Pending,
        CreatedDate = now,
        ExpiresAt = now + setting.Lifetime,
        TargetMessage = ask.Target.Message,
        TargetField = ask.Target.Field,
        TargetRouteValues = ask.Target.RouteValues,
        TargetBodyDigest = ask.Target.BodyDigest,
        TargetDescription = Clip(ask.Target.Description, MaxTargetLength)
    };

    private async Task<SecretSlot> LoadOwnedAsync(string slotId, int userId, CancellationToken ct)
    {
        var slot = await repository.QueryNoTracking<SecretSlot>(s => s.Id == slotId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (slot == null || slot.UserId != userId)
            throw new SecretSlotNotFoundException(slotId);

        return slot;
    }

    // One conditional update: two plans that race for a slot cannot both take it; the one that took it may take it again.
    private async Task<bool> TryTakeAsync(SecretSlotUse use, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var (userId, apiKeyId, target) = (use.Caller.UserId, use.Caller.ApiKeyId, use.Target);

        var taken = await repository.ExecuteUpdateAsync<SecretSlot>(s => s.Id == use.SlotId && s.Kind == SecretSlotKind.Fill && s.UserId == userId && s.ApiKeyId == apiKeyId && s.SpaceId == use.SpaceId && s.TargetMessage == target.Message && s.TargetField == target.Field && s.TargetRouteValues == target.RouteValues && s.TargetBodyDigest == target.BodyDigest && s.EncryptedValue != null && ((s.State == SecretSlotState.Filled && s.ExpiresAt > now) || (s.State == SecretSlotState.Consumed && s.ConsumedByPlanId == use.PlanId)), set => set.SetProperty(s => s.State, SecretSlotState.Consumed).SetProperty(s => s.ConsumedByPlanId, use.PlanId).SetProperty(s => s.ConsumedDate, now), ct).ConfigureAwait(false);

        return taken == 1;
    }

    private async Task InsertGeneratedAsync(SecretSlotUse use, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var value = protector.Protect(WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)), SlotContext);
        var target = use.Target;

        await db.Database.ExecuteSqlRawAsync(InsertGeneratedSql, [use.SlotId, use.SpaceId, use.Caller.UserId, use.Caller.ApiKeyId, "generated", (short)SecretSlotState.Consumed, value, now, now + setting.Lifetime, use.PlanId, target.Message, target.Field, target.RouteValues, target.BodyDigest, Clip(target.Description, MaxTargetLength)], ct).ConfigureAwait(false);
    }

    private Task<bool> AnyPendingAsync(IReadOnlyCollection<string> slotIds, int userId, CancellationToken ct) => repository.AnyAsync<SecretSlot>(s => slotIds.Contains(s.Id) && s.UserId == userId && s.State == SecretSlotState.Pending, ct);

    private static bool IsFor(SecretSlot slot, SecretSlotUse use) => slot.Kind == SecretSlotKind.Fill && slot.UserId == use.Caller.UserId && slot.ApiKeyId == use.Caller.ApiKeyId && slot.SpaceId == use.SpaceId && slot.TargetMessage == use.Target.Message && slot.TargetField == use.Target.Field && slot.TargetRouteValues == use.Target.RouteValues && slot.TargetBodyDigest == use.Target.BodyDigest;

    private static bool IsFilledNow(SecretSlot slot, DateTimeOffset now) => slot.State == SecretSlotState.Filled && slot.ExpiresAt > now;

    private static bool IsTakenBy(SecretSlot slot, string planId) => slot.State == SecretSlotState.Consumed && slot.ConsumedByPlanId == planId;

    // 192 random bits: the id is all a link carries, so it must not be guessable.
    private static string NewId() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

    private static string Clip(string text, int max) => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max];

    private static SecretSlotDto ToDto(SecretSlot slot) => new() { Id = slot.Id, SpaceId = slot.SpaceId, Kind = slot.Kind, Label = slot.Label, Purpose = slot.Purpose, Target = slot.TargetDescription, State = slot.State, CreatedDate = slot.CreatedDate, ExpiresAt = slot.ExpiresAt, FilledDate = slot.FilledDate };
}
