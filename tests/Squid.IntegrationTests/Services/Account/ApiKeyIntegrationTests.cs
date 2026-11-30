using System.Collections.Concurrent;
using System.Data.Common;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Machines;
using Squid.Core.Settings.ApiKeys;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>
/// API keys against real Postgres: the hash-at-rest migration (including what replicas on the previous release still read and write),
/// lookup by hash, expiry, last-used throttling, and bootstrap keys. Redis is replaced by an in-memory <see cref="ICacheManager"/> that records evictions.
/// </summary>
public class ApiKeyIntegrationTests : TestBase
{
    private const string MigrationScript = "20261129_add_user_account_api_key_hash_and_expiry.sql";
    private const string DeriveTrigger = "tr_user_account_api_key_derive_hash";

    private static readonly RecordingCacheManager Cache = new();

    public ApiKeyIntegrationTests() : base("ApiKeys", "squid_it_api_keys", RegisterFakes)
    {
        Cache.Reset();
    }

    [Fact]
    public async Task Migration_BackfillsLegacyRows_LeavesPlaintextUntouched_AndBothLookupsStillMatch()
    {
        var legacy = new[] { ("q1Z9+/legacyUserKeyAAAAAAAAAAAAAAAAAAAAAAAAA=", 5, "CI pipeline", ApiKeyKind.User), ("TentacleBootstrapLegacyKeyBBBBBBBBBBBBBBBBBB=", CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription, ApiKeyKind.Bootstrap), ("AgentBootstrapLegacyKeyCCCCCCCCCCCCCCCCCCCCC=", CurrentUsers.InternalUser.Id, MachineScriptService.KubernetesAgentBootstrapKeyDescription, ApiKeyKind.Bootstrap) };

        try
        {
            await ExecuteSqlAsync($"ALTER TABLE user_account_api_key DISABLE TRIGGER {DeriveTrigger}");

            foreach (var (raw, userId, description, _) in legacy) await InsertLegacyRowAsync(raw, userId, description);

            (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key WHERE key_hash IS NULL")).ShouldBe(3, "the rows must start out shaped like pre-migration rows");

            await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));
        }
        finally
        {
            await ExecuteSqlAsync($"ALTER TABLE user_account_api_key ENABLE TRIGGER {DeriveTrigger}");
        }

        foreach (var (raw, _, _, kind) in legacy)
        {
            var row = await ReadRowAsync("api_key", raw);

            row["api_key"].ShouldBe(raw, "the migration must not alter the plaintext column");
            row["key_hash"].ShouldBe(ApiKeyMaterial.Hash(raw), "Postgres and C# must hash identically");
            row["key_hint"].ShouldBe(raw[..4]);
            Convert.ToInt32(row["kind"]).ShouldBe((int)kind);

            (await OldReplicaLookupAsync(raw)).ShouldBe(1L, "the previous release's plaintext lookup must still find existing keys");
            (await NewLookupFindsAsync(raw)).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task OldReplicaInsert_AfterMigration_GetsItsHashHintAndKindFromTheTrigger()
    {
        const string raw = "OldReplicaBootstrapKeyDDDDDDDDDDDDDDDDDDDDDD=";

        await InsertLegacyRowAsync(raw, CurrentUsers.InternalUser.Id, MachineScriptService.KubernetesAgentBootstrapKeyDescription);

        var row = await ReadRowAsync("api_key", raw);

        row["key_hash"].ShouldBe(ApiKeyMaterial.Hash(raw), "a key created by a replica still on the previous release must authenticate on upgraded ones");
        row["key_hint"].ShouldBe("OldR");
        Convert.ToInt32(row["kind"]).ShouldBe((int)ApiKeyKind.Bootstrap);
        (await NewLookupFindsAsync(raw)).ShouldBeTrue();
    }

    [Fact]
    public async Task NewUserKey_Authenticates_RawValueIsInNoColumn_AndListShowsHintAndExpiry()
    {
        var userId = await InsertUserAsync("alice");

        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, new CreateApiKeyCommand { Description = "ci", ExpiresInDays = 30 }));

        var authenticated = await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey));
        authenticated.ShouldNotBeNull();
        authenticated.Id.ShouldBe(userId);

        var row = await ReadRowAsync("id", created.Id);
        row.Values.ShouldAllBe(v => !(Convert.ToString(v) ?? string.Empty).Contains(created.ApiKey), "the raw value of a user key must not be stored in any column");
        (await OldReplicaLookupAsync(created.ApiKey)).ShouldBe(0L, "the placeholder in api_key must never match a presented key");

        var listed = (await Run<IAccountService, List<Squid.Message.Requests.Account.ApiKeyDto>>(s => s.GetApiKeysAsync(userId))).Single();
        listed.Hint.ShouldBe(created.ApiKey[..8]);
        listed.MaskedKey.ShouldBe($"{created.ApiKey[..8]}****");
        listed.ExpiresAt.ShouldNotBeNull();
        listed.ExpiresAt.Value.ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(30).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(30));
        listed.IsExpired.ShouldBeFalse();
    }

    [Fact]
    public async Task ExpiredKey_IsNotReturnedByLookup()
    {
        var userId = await InsertUserAsync("bob");
        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, "ci"));

        await ExecuteSqlAsync($"UPDATE user_account_api_key SET expires_at = now() - interval '1 minute' WHERE id = {created.Id}");

        (await Run<IAccountService, Squid.Message.Models.Account.UserAccountDto>(s => s.GetByApiKeyAsync(created.ApiKey))).ShouldBeNull();
        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldBeNull();
    }

    [Fact]
    public async Task KeyThatExpiresWhileCached_IsRejectedOnTheCacheHit()
    {
        var userId = await InsertUserAsync("carol");
        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, new CreateApiKeyCommand { Description = "short", ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(2) }));

        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldNotBeNull();
        Cache.Contains(ApiKeyCacheKeys.ForRawKey(created.ApiKey)).ShouldBeTrue("the first use must populate the cache, so the second one is a cache hit");

        await Task.Delay(TimeSpan.FromSeconds(2.5));

        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldBeNull();
    }

    [Fact]
    public async Task DeletedKey_IsNotReturnedByLookup_AndIsEvicted()
    {
        var userId = await InsertUserAsync("dave");
        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, "ci"));

        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldNotBeNull();

        await Run<IAccountService>(s => s.DeleteApiKeyAsync(created.Id, userId));

        Cache.Removed.ShouldContain(ApiKeyCacheKeys.ForRawKey(created.ApiKey));
        (await Run<IAccountService, Squid.Message.Models.Account.UserAccountDto>(s => s.GetByApiKeyAsync(created.ApiKey))).ShouldBeNull();
        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldBeNull();
    }

    [Fact]
    public async Task LastUsed_IsWrittenOncePerInterval_AcrossReplicas()
    {
        var userId = await InsertUserAsync("erin");
        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, "ci"));
        var t0 = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        await RecordUseOnNewReplicaAsync(created.Id, t0);
        await RecordUseOnNewReplicaAsync(created.Id, t0.AddMinutes(10));

        (await LastUsedAtAsync(created.Id)).ShouldBe(t0, "a second replica inside the interval must not overwrite last_used_at");

        await RecordUseOnNewReplicaAsync(created.Id, t0.AddMinutes(61));

        (await LastUsedAtAsync(created.Id)).ShouldBe(t0.AddMinutes(61));
    }

    [Fact]
    public async Task BootstrapKey_StaysReadableForInstallScripts_AndRotationDisablesAndEvictsIt()
    {
        await InsertUserAsync(CurrentUsers.InternalUser.Name, CurrentUsers.InternalUser.Id);

        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription));
        var found = await Run<IAccountService, ApiKeyWithSecret>(s => s.FindApiKeyByDescriptionAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription));

        found.ApiKey.ShouldBe(created.ApiKey, "install-script generation embeds the raw bootstrap key");
        Convert.ToInt32((await ReadRowAsync("id", created.Id))["kind"]).ShouldBe((int)ApiKeyKind.Bootstrap);
        (await OldReplicaLookupAsync(created.ApiKey)).ShouldBe(1L, "agents installed from a script must also register through replicas still on the previous release");
        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldNotBeNull();

        var disabled = await Run<IAccountService, int>(s => s.DisableApiKeysByDescriptionAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription));

        disabled.ShouldBe(1);
        Cache.Removed.ShouldContain(ApiKeyCacheKeys.ForRawKey(created.ApiKey));
        Cache.Removed.ShouldContain(ApiKeyCacheKeys.PreviousReleaseForRawKey(created.ApiKey), "a rotated (possibly leaked) bootstrap key must also leave the cache of replicas still on the previous release");
        (await Run<IAccountService, ApiKeyWithSecret>(s => s.FindApiKeyByDescriptionAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription))).ShouldBeNull();
        (await Run<IApiKeyAuthenticationService, Squid.Message.Models.Account.UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldBeNull();
    }

    [Fact]
    public async Task DeletingALegacyKey_AlsoEvictsThePreviousReleasesCacheEntry()
    {
        const string raw = "q1Z9+/legacyKeyStillServedByOldReplicasAAAAAA=";
        var userId = await InsertUserAsync("frank");
        await InsertLegacyRowAsync(raw, userId, "laptop");
        var keyId = Convert.ToInt32((await ReadRowAsync("api_key", raw))["id"]);

        await Run<IAccountService>(s => s.DeleteApiKeyAsync(keyId, userId));

        Cache.Removed.ShouldContain(ApiKeyCacheKeys.ForRawKey(raw));
        Cache.Removed.ShouldContain(ApiKeyCacheKeys.PreviousReleaseForRawKey(raw), "a replica on the previous release would otherwise keep serving the deleted key from its cache for up to an hour");
    }

    [Fact]
    public async Task DeletingAHashedUserKey_EvictsNoKeyContainingTheRawValue()
    {
        var userId = await InsertUserAsync("gina");
        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, "ci"));

        await Run<IAccountService>(s => s.DeleteApiKeyAsync(created.Id, userId));

        Cache.Removed.ShouldBe(new[] { ApiKeyCacheKeys.ForRawKey(created.ApiKey) });
    }

    [Fact]
    public async Task KeyHash_IsUnique()
    {
        var hash = ApiKeyMaterial.Hash("duplicate");

        await ExecuteSqlAsync($"INSERT INTO user_account_api_key (user_account_id, api_key, key_hash, created_date) VALUES (1, 'first', '{hash}', now())");

        var ex = await Should.ThrowAsync<PostgresException>(() => ExecuteSqlAsync($"INSERT INTO user_account_api_key (user_account_id, api_key, key_hash, created_date) VALUES (1, 'second', '{hash}', now())"));

        ex.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        ex.ConstraintName.ShouldBe("ux_user_account_api_key_key_hash");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static void RegisterFakes(ContainerBuilder builder)
    {
        builder.RegisterInstance(new Mock<IUserTokenService>().Object).As<IUserTokenService>();
        builder.RegisterInstance(Cache).As<ICacheManager>();
    }

    private async Task RecordUseOnNewReplicaAsync(int keyId, DateTimeOffset now)
    {
        await Run<IRepository, IAccountService>(async (repository, accountService) =>
        {
            var replica = new ApiKeyAuthenticationService(repository, accountService, Cache, new ApiKeyUsageGate(new ApiKeySetting()));

            await replica.RecordUseAsync(keyId, now);
        });
    }

    private async Task<DateTimeOffset?> LastUsedAtAsync(int keyId)
    {
        return await Run<IRepository, DateTimeOffset?>(async repository => (await repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == keyId).SingleAsync()).LastUsedAt);
    }

    private async Task<bool> NewLookupFindsAsync(string rawKey)
    {
        return await Run<IRepository, bool>(repository => repository.QueryNoTracking(ApiKeyLookup.ActiveByRawKey(rawKey)).AnyAsync());
    }

    private Task<long> OldReplicaLookupAsync(string rawKey) => ScalarAsync<long>("SELECT count(*) FROM user_account_api_key WHERE api_key = @p AND NOT is_disabled", rawKey);

    private async Task<int> InsertUserAsync(string userName, int? id = null)
    {
        var sql = id.HasValue
            ? "INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, created_date, last_modified_date) VALUES (@id, @p, upper(@p), @p, 'x', false, false, now(), now()) RETURNING id"
            : "INSERT INTO user_account (user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, created_date, last_modified_date) VALUES (@p, upper(@p), @p, 'x', false, false, now(), now()) RETURNING id";

        return await ScalarAsync<int>(sql, userName, id);
    }

    private Task InsertLegacyRowAsync(string rawKey, int userId, string description)
    {
        // Exactly the columns the previous release writes.
        return ExecuteSqlAsync("INSERT INTO user_account_api_key (user_account_id, api_key, description, is_disabled, created_date, last_modified_date) VALUES (@id, @p, @d, false, now(), now())", rawKey, userId, description);
    }

    private async Task<Dictionary<string, object>> ReadRowAsync(string column, object value)
    {
        return await WithCommandAsync($"SELECT * FROM user_account_api_key WHERE {column} = @p", value, null, null, async command =>
        {
            await using var reader = await command.ExecuteReaderAsync();

            (await reader.ReadAsync()).ShouldBeTrue($"no api key row with {column} = {value}");

            return Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i));
        });
    }

    private Task<T> ScalarAsync<T>(string sql, object p = null, int? id = null) => WithCommandAsync(sql, p, id, null, async command => (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T)));

    private Task ExecuteSqlAsync(string sql, object p = null, int? id = null, string d = null) => WithCommandAsync(sql, p, id, d, command => command.ExecuteNonQueryAsync());

    private async Task<T> WithCommandAsync<T>(string sql, object p, int? id, string d, Func<DbCommand, Task<T>> action)
    {
        return await Run<SquidDbContext, T>(async context =>
        {
            var connection = context.Database.GetDbConnection();
            await connection.OpenAsync();

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            AddParameter(command, "p", p);
            AddParameter(command, "id", id);
            AddParameter(command, "d", d);

            return await action(command);
        });
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        if (!command.CommandText.Contains($"@{name}")) return;

        command.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
    }

    private sealed class RecordingCacheManager : ICacheManager
    {
        private readonly ConcurrentDictionary<string, object> _entries = new();

        public ConcurrentBag<string> Removed { get; private set; } = new();

        public void Reset()
        {
            _entries.Clear();
            Removed = new ConcurrentBag<string>();
        }

        public bool Contains(string key) => _entries.ContainsKey(key);

        public Task<T> GetAsync<T>(string key, ICachingSetting setting, CancellationToken cancellationToken) where T : class => Task.FromResult(_entries.TryGetValue(key, out var value) ? (T)value : null);

        public Task<T> UsingCacheAsync<T>(string key, ICachingSetting setting, Func<string, Task<T>> whenNotFound, CancellationToken cancellationToken = default) where T : class => GetOrAddAsync(key, whenNotFound, setting, cancellationToken);

        public async Task<T> GetOrAddAsync<T>(string key, Func<string, Task<T>> whenNotFound, ICachingSetting setting, CancellationToken cancellationToken = default) where T : class
        {
            if (_entries.TryGetValue(key, out var cached)) return (T)cached;

            var result = await whenNotFound(key);

            if (result != null) _entries[key] = result;

            return result;
        }

        public Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> whenNotFound, ICachingSetting setting, CancellationToken cancellationToken = default) where T : class => GetOrAddAsync(key, _ => whenNotFound(), setting, cancellationToken);

        public Task SetAsync(string key, object data, ICachingSetting setting, CancellationToken cancellationToken = default)
        {
            if (data != null) _entries[key] = data;

            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, ICachingSetting setting, CancellationToken cancellationToken = default)
        {
            _entries.TryRemove(key, out _);
            Removed.Add(key);

            return Task.CompletedTask;
        }
    }
}
