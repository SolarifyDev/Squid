using System.Data.Common;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Machines;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Message.Requests.Account;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>
/// Service accounts and key management against real Postgres: the <c>is_service</c> migration on existing users, the system-wide key list
/// (one joined query: filters, paging, counts, stable order), keys created for a service account, revocation through the shared path
/// (cache eviction), and bootstrap keys staying out of reach. Redis is replaced by an in-memory <see cref="ICacheManager"/> that records evictions.
/// </summary>
public class ApiKeyManagementIntegrationTests : IntegrationTestBase<ApiKeyManagementIntegrationTests>
{
    private const string MigrationScript = "20261130_add_user_account_is_service.sql";

    private static readonly RecordingCacheManager Cache = new();

    public ApiKeyManagementIntegrationTests() : base("ApiKeyManagement", "squid_it_api_key_management", RegisterFakes)
    {
        Cache.Reset();
    }

    [Fact]
    public async Task Migration_OnADatabaseWithExistingUsers_MakesEveryOneOfThemAPerson()
    {
        await ExecuteSqlAsync("ALTER TABLE user_account DROP COLUMN is_service");
        await InsertUserAsync("existing-a", isService: null);
        await InsertUserAsync("existing-b", isService: null);

        await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));
        await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));

        (await ScalarAsync<long>("SELECT count(*) FROM user_account WHERE is_service = false")).ShouldBe(2L);
        (await ScalarAsync<string>("SELECT is_nullable FROM information_schema.columns WHERE table_name = 'user_account' AND column_name = 'is_service'")).ShouldBe("NO");
        (await Run<IAccountService, List<UserAccountDto>>(s => s.GetAllAsync())).ShouldAllBe(u => !u.IsService);
    }

    [Fact]
    public async Task ServiceAccount_KeyCreatedForIt_Authenticates_AndItsRawValueIsStoredNowhere()
    {
        var adminId = await InsertUserAsync("admin");
        var service = await Run<IAccountService, CreateUserResponseData>(s => s.CreateUserAsync(new CreateUserCommand { UserName = "publisher", IsService = true }));

        var created = await Run<IApiKeyManagementService, CreateUserApiKeyResponseData>(s => s.CreateForUserAsync(adminId, service.UserAccount.Id, new CreateUserApiKeyCommand { Purpose = "CI publisher", ExpiresInDays = 30 }));

        var owner = await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey));
        owner.Id.ShouldBe(service.UserAccount.Id);
        owner.IsService.ShouldBeTrue();
        created.ExpiresAt.ShouldNotBeNull();

        (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key k WHERE position(@p in k::text) > 0", created.ApiKey)).ShouldBe(0L, "no column of the key row may hold the raw key");
        (await ScalarAsync<long>("SELECT count(*) FROM user_account u WHERE position(@p in u::text) > 0", created.ApiKey)).ShouldBe(0L);
        (await Run<IApiKeyManagementService, PagedResult<ApiKeySummaryDto>>(s => s.ListForUserAsync(service.UserAccount.Id, new ListUserApiKeysRequest()))).Items.Single().Hint.ShouldBe(created.ApiKey[..8]);
    }

    [Fact]
    public async Task Create_ForAnotherPerson_IsRefused_AndStoresNothing()
    {
        var alice = await InsertUserAsync("alice");
        var bob = await InsertUserAsync("bob");

        await Should.ThrowAsync<ApiKeyForAnotherPersonException>(() => Run<IApiKeyManagementService, CreateUserApiKeyResponseData>(s => s.CreateForUserAsync(alice, bob, new CreateUserApiKeyCommand { Purpose = "x" })));

        (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key")).ShouldBe(0L);
    }

    [Fact]
    public async Task RevokingThroughTheNewPath_EvictsTheCachedIdentity_AndTheKeyStopsWorking()
    {
        var alice = await InsertUserAsync("alice");
        var created = await Run<IApiKeyManagementService, CreateUserApiKeyResponseData>(s => s.CreateForUserAsync(alice, alice, new CreateUserApiKeyCommand { Purpose = "laptop" }));

        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldNotBeNull();
        Cache.Contains(ApiKeyCacheKeys.ForRawKey(created.ApiKey)).ShouldBeTrue("the identity must be cached first, so the revocation has something to evict");

        await Run<IApiKeyManagementService>(s => s.RevokeForUserAsync(alice, created.Id));

        Cache.Removed.ShouldContain(ApiKeyCacheKeys.ForRawKey(created.ApiKey));
        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(created.ApiKey))).ShouldBeNull();
        await Should.ThrowAsync<ApiKeyNotFoundException>(() => Run<IApiKeyManagementService>(s => s.RevokeForUserAsync(alice, created.Id)));
    }

    [Fact]
    public async Task RevokingALegacyKeyThroughTheNewPath_AlsoEvictsThePreviousReleasesEntry()
    {
        const string raw = "q1Z9+/legacyManagedKeyAAAAAAAAAAAAAAAAAAAAAA=";
        var alice = await InsertUserAsync("alice");
        await ExecuteSqlAsync("INSERT INTO user_account_api_key (user_account_id, api_key, description, is_disabled, created_date, last_modified_date) VALUES (@id, @p, 'old laptop', false, now(), now())", raw, alice);
        var keyId = await ScalarAsync<int>("SELECT id FROM user_account_api_key WHERE api_key = @p", raw);

        await Run<IApiKeyManagementService>(s => s.RevokeForUserAsync(alice, keyId));

        Cache.Removed.ShouldContain(ApiKeyCacheKeys.ForRawKey(raw));
        Cache.Removed.ShouldContain(ApiKeyCacheKeys.PreviousReleaseForRawKey(raw));
    }

    [Fact]
    public async Task BootstrapKeys_AreListedWithTheirKind_ButCannotBeCreatedOrRevokedHere()
    {
        await InsertUserAsync(CurrentUsers.InternalUser.Name, id: CurrentUsers.InternalUser.Id, isSystem: true);
        var bootstrap = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription));

        await Should.ThrowAsync<ApiKeyForSystemUserException>(() => Run<IApiKeyManagementService, CreateUserApiKeyResponseData>(s => s.CreateForUserAsync(CurrentUsers.InternalUser.Id, CurrentUsers.InternalUser.Id, new CreateUserApiKeyCommand { Purpose = MachineScriptService.TentacleBootstrapKeyDescription })));
        await Should.ThrowAsync<BootstrapApiKeyNotRevocableException>(() => Run<IApiKeyManagementService>(s => s.RevokeForUserAsync(CurrentUsers.InternalUser.Id, bootstrap.Id)));

        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(bootstrap.ApiKey))).ShouldNotBeNull("a refused revocation must leave the bootstrap key working");
        var listed = (await ListAllAsync(new ListApiKeysRequest())).Items.Single();
        listed.Kind.ShouldBe(ApiKeyKind.Bootstrap);
        listed.OwnerUserId.ShouldBe(CurrentUsers.InternalUser.Id);
        (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key")).ShouldBe(1L);
    }

    [Fact]
    public async Task ListAll_FiltersPagesAndCounts_InAStableNewestFirstOrder()
    {
        var keys = await SeedKeysForListingAsync();

        var all = await ListAllAsync(new ListApiKeysRequest { Take = 500 });
        all.TotalCount.ShouldBe(5, "the revoked key is not listed");
        all.Items.Select(k => k.Id).ShouldBe([keys["expiring"], keys["publisher-b"], keys["publisher-a"], keys["expired"], keys["laptop"]], "newest first; the two keys created at the same instant by the higher id first");

        var pages = new[] { await ListAllAsync(new ListApiKeysRequest { Skip = 0, Take = 2 }), await ListAllAsync(new ListApiKeysRequest { Skip = 2, Take = 2 }), await ListAllAsync(new ListApiKeysRequest { Skip = 4, Take = 2 }) };
        pages.SelectMany(p => p.Items).Select(k => k.Id).ShouldBe(all.Items.Select(k => k.Id), "pages must neither overlap nor skip");
        pages.ShouldAllBe(p => p.TotalCount == 5);

        var publishers = await ListAllAsync(new ListApiKeysRequest { Purpose = "PUBLISH" });
        publishers.Items.Select(k => k.Id).ShouldBe([keys["publisher-b"], keys["publisher-a"]]);
        publishers.TotalCount.ShouldBe(2);
        publishers.Items.ShouldAllBe(k => k.OwnerIsServiceAccount && k.OwnerDisplayName == "publisher" && k.Purpose.StartsWith("Publish"));

        (await ListAllAsync(new ListApiKeysRequest { UserId = keys["alice"] })).Items.Select(k => k.Id).ShouldBe([keys["expiring"], keys["expired"], keys["laptop"]]);
        (await ListAllAsync(new ListApiKeysRequest { State = ApiKeyState.Expired })).Items.Select(k => k.Id).ShouldBe([keys["expired"]]);
        (await ListAllAsync(new ListApiKeysRequest { State = ApiKeyState.Expiring, ExpiringWithinDays = 7 })).Items.Select(k => k.Id).ShouldBe([keys["expiring"]]);
        (await ListAllAsync(new ListApiKeysRequest { State = ApiKeyState.Expiring, ExpiringWithinDays = 1 })).TotalCount.ShouldBe(0);
        (await ListAllAsync(new ListApiKeysRequest { State = ApiKeyState.Active })).TotalCount.ShouldBe(4);
        (await ListAllAsync(new ListApiKeysRequest { Purpose = "publish", UserId = keys["alice"] })).TotalCount.ShouldBe(0, "filters combine");
        (await ListAllAsync(new ListApiKeysRequest { State = ApiKeyState.Expired })).Items.Single().IsExpired.ShouldBeTrue();
    }

    [Fact]
    public async Task ListAll_PurposeIsMatchedLiterally_NotAsAPattern()
    {
        var alice = await InsertUserAsync("alice");
        await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(alice, "deploy 100% green"));
        await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(alice, "deploy_x"));

        (await ListAllAsync(new ListApiKeysRequest { Purpose = "100%" })).TotalCount.ShouldBe(1);
        (await ListAllAsync(new ListApiKeysRequest { Purpose = "y_x" })).TotalCount.ShouldBe(1);
        (await ListAllAsync(new ListApiKeysRequest { Purpose = "%" })).TotalCount.ShouldBe(1);
    }

    [Fact]
    public async Task LegacyRevocation_OfAnotherUsersKey_AnswersLikeAMissingId_AndLeavesTheKeyWorking()
    {
        var alice = await InsertUserAsync("alice");
        var bob = await InsertUserAsync("bob");
        var aliceKey = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(alice, "alice laptop"));
        var bobKey = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(bob, "bob laptop"));
        const int missingId = 987654;

        var notYours = await Should.ThrowAsync<InvalidOperationException>(() => Run<IAccountService>(s => s.DeleteApiKeyAsync(bobKey.Id, alice)));
        var missing = await Should.ThrowAsync<InvalidOperationException>(() => Run<IAccountService>(s => s.DeleteApiKeyAsync(missingId, alice)));

        notYours.Message.ShouldBe(missing.Message.Replace(missingId.ToString(), bobKey.Id.ToString()));
        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(bobKey.ApiKey))).ShouldNotBeNull("bob's key must survive alice's attempt");
        Cache.Removed.ShouldNotContain(ApiKeyCacheKeys.ForRawKey(bobKey.ApiKey));

        await Run<IAccountService>(s => s.DeleteApiKeyAsync(aliceKey.Id, alice));

        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(aliceKey.ApiKey))).ShouldBeNull();
    }

    [Fact]
    public async Task LegacyRevocation_OfABootstrapKey_IsRefused_EvenByItsOwner()
    {
        await InsertUserAsync(CurrentUsers.InternalUser.Name, id: CurrentUsers.InternalUser.Id, isSystem: true);
        var bootstrap = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription));

        await Should.ThrowAsync<InvalidOperationException>(() => Run<IAccountService>(s => s.DeleteApiKeyAsync(bootstrap.Id, CurrentUsers.InternalUser.Id)));

        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(bootstrap.ApiKey))).ShouldNotBeNull();
    }

    [Fact]
    public async Task LegacyCreate_ThroughTheMediator_RefusesASystemUser_ButTheInstallScriptPathStillMintsTheBootstrapKey()
    {
        await InsertUserAsync(CurrentUsers.InternalUser.Name, id: CurrentUsers.InternalUser.Id, isSystem: true);

        await Should.ThrowAsync<ApiKeyForSystemUserException>(() => Run<IMediator>(m => m.SendAsync<CreateApiKeyCommand, CreateApiKeyResponse>(new CreateApiKeyCommand { Description = "permanent" }), AsHttpCaller(CurrentUsers.InternalUser.Id)));
        (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key")).ShouldBe(0L, "a bootstrap-key holder must not mint a key that survives rotation");

        var script = await Run<IMachineScriptService, Squid.Message.Commands.Machine.GenerateTentacleInstallScriptResponse>(s => s.GenerateTentacleInstallScriptAsync(new Squid.Message.Commands.Machine.GenerateTentacleInstallScriptCommand { MachineName = "web-1", ServerUrl = "https://squid.test", ServerCommsUrl = "https://squid.test:10943" }, CancellationToken.None));

        script.ShouldNotBeNull();
        (await ScalarAsync<long>($"SELECT count(*) FROM user_account_api_key WHERE user_account_id = {CurrentUsers.InternalUser.Id} AND kind = {(int)ApiKeyKind.Bootstrap} AND NOT is_disabled")).ShouldBe(1L, "the internal install-script path keeps creating the bootstrap key");
    }

    [Fact]
    public async Task LegacyCreate_ThroughTheMediator_StillWorksForAPersonActingAsThemselves()
    {
        var alice = await InsertUserAsync("alice");

        var created = await Run<IMediator, CreateApiKeyResponse>(m => m.SendAsync<CreateApiKeyCommand, CreateApiKeyResponse>(new CreateApiKeyCommand { Description = "rotated by automation" }), AsHttpCaller(alice));

        (await Run<IApiKeyAuthenticationService, UserAccountDto>(s => s.AuthenticateAsync(created.Data.ApiKey))).Id.ShouldBe(alice);
    }

    [Theory]
    [InlineData(null, ApiKeyKind.User)]
    [InlineData(ApiKeyKind.User, ApiKeyKind.User)]
    [InlineData(ApiKeyKind.AiAgent, ApiKeyKind.AiAgent)]
    public async Task Create_ThroughTheMediator_StoresTheRequestedKind_AndTheKeyAuthenticatesCarryingIt(ApiKeyKind? requested, ApiKeyKind expected)
    {
        var alice = await InsertUserAsync("alice");

        var created = await Run<IMediator, CreateUserApiKeyResponse>(m => m.SendAsync<CreateUserApiKeyCommand, CreateUserApiKeyResponse>(new CreateUserApiKeyCommand { Purpose = "agent", Kind = requested }), AsHttpCaller(alice));

        created.Data.Kind.ShouldBe(expected);
        (await ScalarAsync<short>("SELECT kind FROM user_account_api_key WHERE id = @id", null, created.Data.Id)).ShouldBe((short)expected);
        (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key k WHERE position(@p in k::text) > 0", created.Data.ApiKey)).ShouldBe(0L, "an AI-agent key is stored like a user key: only its hash");

        var authenticated = await Run<IApiKeyAuthenticationService, ApiKeyAuthenticationResultDto>(s => s.AuthenticateKeyAsync(created.Data.ApiKey));
        authenticated.Outcome.ShouldBe(ApiKeyAuthenticationOutcome.Authenticated);
        authenticated.Identity.Kind.ShouldBe(expected);
        authenticated.Identity.User.Id.ShouldBe(alice);
        (await ListAllAsync(new ListApiKeysRequest())).Items.Single().Kind.ShouldBe(expected);
    }

    [Fact]
    public async Task AnAiAgentKey_CachedByThePreviousReleaseWithoutItsKind_IsNeverReadBack()
    {
        var alice = await InsertUserAsync("alice");
        var created = await Run<IMediator, CreateUserApiKeyResponse>(m => m.SendAsync<CreateUserApiKeyCommand, CreateUserApiKeyResponse>(new CreateUserApiKeyCommand { Purpose = "agent", Kind = ApiKeyKind.AiAgent }), AsHttpCaller(alice));
        var previousReleaseEntry = new ApiKeyIdentityDto { KeyId = created.Data.Id, KeyHint = created.Data.Hint, User = new UserAccountDto { Id = alice } };

        await Cache.GetOrAddAsync(ApiKeyCacheKeys.PreviousHashFor(ApiKeyMaterial.Hash(created.Data.ApiKey)), _ => Task.FromResult(previousReleaseEntry), new RedisCachingSetting());

        var authenticated = await Run<IApiKeyAuthenticationService, ApiKeyAuthenticationResultDto>(s => s.AuthenticateKeyAsync(created.Data.ApiKey));

        authenticated.Identity.Kind.ShouldBe(ApiKeyKind.AiAgent, "an entry cached without the kind reads back as kind 0; read during a rolling upgrade, it would let an AI-agent key pass as an ordinary one");
    }

    [Fact]
    public async Task Create_ThroughTheMediator_AskingForABootstrapKey_IsInvalid_AndStoresNothing()
    {
        var alice = await InsertUserAsync("alice");

        await Should.ThrowAsync<FluentValidation.ValidationException>(() => Run<IMediator>(m => m.SendAsync<CreateUserApiKeyCommand, CreateUserApiKeyResponse>(new CreateUserApiKeyCommand { Purpose = "sneaky", Kind = ApiKeyKind.Bootstrap }), AsHttpCaller(alice)));

        (await ScalarAsync<long>("SELECT count(*) FROM user_account_api_key")).ShouldBe(0L);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ApiKeyKind.User)]
    [InlineData(ApiKeyKind.AiAgent)]
    public async Task Create_ByAnAiAgentCall_IsAlwaysAnAiAgentKey_WhateverKindItAsksFor(ApiKeyKind? requested)
    {
        var alice = await InsertUserAsync("alice");

        var created = await WithinAiAgentKeyRequestAsync(alice, () => Run<IApiKeyManagementService, CreateUserApiKeyResponseData>(s => s.CreateForUserAsync(alice, alice, new CreateUserApiKeyCommand { Purpose = "laundered", Kind = requested })));

        created.Kind.ShouldBe(ApiKeyKind.AiAgent);
        (await ScalarAsync<short>("SELECT kind FROM user_account_api_key WHERE id = @id", null, created.Id)).ShouldBe((short)ApiKeyKind.AiAgent, "an agent must not mint itself an ordinary key and stop being recognised as an agent");
        (await Run<IApiKeyAuthenticationService, ApiKeyAuthenticationResultDto>(s => s.AuthenticateKeyAsync(created.ApiKey))).Identity.Kind.ShouldBe(ApiKeyKind.AiAgent);
    }

    [Fact]
    public async Task LegacyCreate_ByAnAiAgentCall_IsAlsoAnAiAgentKey()
    {
        var alice = await InsertUserAsync("alice");

        var created = await WithinAiAgentKeyRequestAsync(alice, () => Run<IApiKeyManagementService, CreateApiKeyResponseData>(s => s.CreateForCallerAsync(alice, new CreateApiKeyCommand { Description = "laundered" })));

        (await ScalarAsync<short>("SELECT kind FROM user_account_api_key WHERE id = @id", null, created.Id)).ShouldBe((short)ApiKeyKind.AiAgent);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Runs <paramref name="body"/> inside an ambient HTTP request authenticated the way the API-key handler authenticates an AI-agent key.</summary>
    private async Task<T> WithinAiAgentKeyRequestAsync<T>(int ownerId, Func<Task<T>> body)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, ownerId.ToString()), new Claim(ClaimTypes.Name, "agent"), new Claim(SquidClaimTypes.ApiKeyId, "1"), new Claim(SquidClaimTypes.ApiKeyKind, nameof(ApiKeyKind.AiAgent)) }, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

        accessor.HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };

        try
        {
            return await body();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static Action<ContainerBuilder> AsHttpCaller(int userId) => builder => builder.RegisterInstance<ICurrentUser>(new HttpCaller(userId)).SingleInstance();

    private sealed class HttpCaller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"caller-{id}";
        public bool IsInternal => false;
    }

    private static void RegisterFakes(ContainerBuilder builder)
    {
        builder.RegisterInstance(new Mock<IUserTokenService>().Object).As<IUserTokenService>();
        builder.RegisterInstance(Cache).As<ICacheManager>();
    }

    private async Task<Dictionary<string, int>> SeedKeysForListingAsync()
    {
        var t0 = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var alice = await InsertUserAsync("alice");
        var publisher = await InsertUserAsync("publisher", isService: true);

        var keys = new Dictionary<string, int> { ["alice"] = alice };

        keys["laptop"] = await AddKeyAsync(alice, "Laptop", t0, null);
        keys["expired"] = await AddKeyAsync(alice, "Old CI", t0.AddDays(1), DateTimeOffset.UtcNow.AddDays(-1));
        keys["publisher-a"] = await AddKeyAsync(publisher, "Publish from main", t0.AddDays(2), null);
        keys["publisher-b"] = await AddKeyAsync(publisher, "Publish from release", t0.AddDays(2), null);
        keys["expiring"] = await AddKeyAsync(alice, "Short-lived", t0.AddDays(3), DateTimeOffset.UtcNow.AddDays(3));

        var revoked = await AddKeyAsync(alice, "Publish (revoked)", t0.AddDays(4), null);
        await Run<IApiKeyManagementService>(s => s.RevokeForUserAsync(alice, revoked));

        return keys;
    }

    private async Task<int> AddKeyAsync(int userId, string description, DateTimeOffset createdDate, DateTimeOffset? expiresAt)
    {
        var created = await Run<IAccountService, CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(userId, new CreateApiKeyCommand { Description = description }));

        await ExecuteSqlAsync($"UPDATE user_account_api_key SET created_date = @p, expires_at = {(expiresAt.HasValue ? $"'{expiresAt.Value:O}'" : "NULL")} WHERE id = @id", createdDate, created.Id);

        return created.Id;
    }

    private Task<PagedResult<ApiKeySummaryDto>> ListAllAsync(ListApiKeysRequest request) => Run<IApiKeyManagementService, PagedResult<ApiKeySummaryDto>>(s => s.ListAllAsync(request));

    private Task<int> InsertUserAsync(string userName, int? id = null, bool? isService = false, bool isSystem = false)
    {
        var serviceColumn = isService.HasValue ? ", is_service" : string.Empty;
        var serviceValue = isService.HasValue ? $", {isService.Value.ToString().ToLowerInvariant()}" : string.Empty;
        var idColumn = id.HasValue ? "id, " : string.Empty;
        var idValue = id.HasValue ? "@id, " : string.Empty;

        return ScalarAsync<int>($"INSERT INTO user_account ({idColumn}user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, created_date, last_modified_date{serviceColumn}) VALUES ({idValue}@p, upper(@p), @p, 'x', false, {isSystem.ToString().ToLowerInvariant()}, now(), now(){serviceValue}) RETURNING id", userName, id);
    }

    private Task<T> ScalarAsync<T>(string sql, object p = null, int? id = null) => WithCommandAsync(sql, p, id, async command => (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T)));

    private Task ExecuteSqlAsync(string sql, object p = null, int? id = null) => WithCommandAsync(sql, p, id, command => command.ExecuteNonQueryAsync());

    private async Task<T> WithCommandAsync<T>(string sql, object p, int? id, Func<DbCommand, Task<T>> action)
    {
        return await Run<SquidDbContext, T>(async context =>
        {
            var connection = context.Database.GetDbConnection();
            await connection.OpenAsync();

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            AddParameter(command, "p", p);
            AddParameter(command, "id", id);

            return await action(command);
        });
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        if (!command.CommandText.Contains($"@{name}")) return;

        command.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
    }
}
