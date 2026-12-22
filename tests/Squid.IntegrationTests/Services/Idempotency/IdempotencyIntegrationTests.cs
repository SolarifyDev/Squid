using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Idempotency;
using Squid.Message.Constants;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Models.Idempotency;

namespace Squid.IntegrationTests.Services.Idempotency;

/// <summary>
/// The <c>Idempotency-Key</c> header against real Postgres, through the real Mediator pipe (space, authorization, unit of work, validation,
/// idempotency) and a real command (<see cref="CreateApiKeyCommand"/>: it writes a row and answers a secret) inside an ambient HTTP request:
/// a retry runs once and replays the same answer without its secret, a different request with the key is refused, concurrent duplicates run
/// once, a failed command keeps no key, a dead reservation is taken over exactly once, and old records are purged.
/// </summary>
public class IdempotencyIntegrationTests : IntegrationTestBase<IdempotencyIntegrationTests>
{
    private const string MigrationScript = "20261203_add_idempotency_record.sql";

    private static readonly RecordingCacheManager Cache = new();

    public IdempotencyIntegrationTests() : base("Idempotency", "squid_it_idempotency", Register)
    {
    }

    [Fact]
    public async Task Migration_IsRepeatable_AndCreatesTheScopedUniqueKey_WithoutForeignKeys()
    {
        await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));

        (await ScalarAsync<string>("SELECT string_agg(a.attname, ',' ORDER BY array_position(c.conkey, a.attnum)) FROM pg_constraint c JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey) WHERE c.conname = 'ux_idempotency_record_scope'")).ShouldBe("user_id,api_key_id,space_id,message_type,idempotency_key");
        (await ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conrelid = 'idempotency_record'::regclass AND contype = 'f'")).ShouldBe(0L);
    }

    [Fact]
    public async Task SameKeyTwice_RunsOnce_AndReplaysTheSameAnswer_WithoutTheSecret()
    {
        var userId = await InsertUserAsync("retrier");

        var first = await SendAsync(Session(userId), "create-key-1", new CreateApiKeyCommand { Description = "ci" });
        var second = await SendAsync(Session(userId), "create-key-1", new CreateApiKeyCommand { Description = "ci" });

        first.Data.ApiKey.ShouldNotBeNullOrEmpty();
        second.Data.Id.ShouldBe(first.Data.Id);
        second.Data.Description.ShouldBe("ci");
        second.Data.ApiKey.ShouldBeNull("the secret is never stored, so a replay cannot answer it");
        (await KeysOfAsync(userId)).ShouldBe(1L);
        (await ScalarAsync<long>("SELECT count(*) FROM idempotency_record r WHERE position(@p in r::text) > 0", first.Data.ApiKey)).ShouldBe(0L, "no column may hold the raw key");
        (await ScalarAsync<short>("SELECT status FROM idempotency_record")).ShouldBe((short)IdempotencyRecordStatus.Completed);
    }

    [Fact]
    public async Task SameKey_DifferentRequest_IsRefused_AndRunsNothing()
    {
        var userId = await InsertUserAsync("reuser");

        await SendAsync(Session(userId), "create-key-2", new CreateApiKeyCommand { Description = "ci" });

        await Should.ThrowAsync<IdempotencyKeyReusedException>(() => SendAsync(Session(userId), "create-key-2", new CreateApiKeyCommand { Description = "another" }));

        (await KeysOfAsync(userId)).ShouldBe(1L);
    }

    [Fact]
    public async Task WithoutTheHeader_EveryCallRuns_AndNothingIsRecorded()
    {
        var userId = await InsertUserAsync("plain");

        var first = await SendAsync(Session(userId), null, new CreateApiKeyCommand { Description = "ci" });
        var second = await SendAsync(Session(userId), null, new CreateApiKeyCommand { Description = "ci" });

        second.Data.Id.ShouldNotBe(first.Data.Id);
        second.Data.ApiKey.ShouldNotBeNullOrEmpty();
        (await KeysOfAsync(userId)).ShouldBe(2L);
        (await RecordsAsync()).ShouldBe(0L);
    }

    [Fact]
    public async Task TheSameKey_FromAnotherApiKeyOfTheSameUser_IsAnotherCall()
    {
        var userId = await InsertUserAsync("two-agents");

        await SendAsync(ApiKeyRequest(userId, apiKeyId: 501), "shared-key", new CreateApiKeyCommand { Description = "ci" });
        await SendAsync(ApiKeyRequest(userId, apiKeyId: 502), "shared-key", new CreateApiKeyCommand { Description = "ci" });

        (await KeysOfAsync(userId)).ShouldBe(2L);
        (await ScalarAsync<string>("SELECT string_agg(api_key_id::text, ',' ORDER BY api_key_id) FROM idempotency_record")).ShouldBe("501,502");
    }

    [Fact]
    public async Task FailedCommand_KeepsNoKey_SoTheRetryRunsAgain()
    {
        var systemUserId = await InsertUserAsync("system-owner", isSystem: true);

        await Should.ThrowAsync<ApiKeyForSystemUserException>(() => SendAsync(Session(systemUserId), "fails", new CreateApiKeyCommand { Description = "ci" }));
        (await RecordsAsync()).ShouldBe(0L);

        await Should.ThrowAsync<ApiKeyForSystemUserException>(() => SendAsync(Session(systemUserId), "fails", new CreateApiKeyCommand { Description = "ci" }));
    }

    [Fact]
    public async Task ConcurrentDuplicates_RunOnce_EveryOtherAnswerIsTheSameResultOrInProgress()
    {
        var userId = await InsertUserAsync("racer");

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => OutcomeAsync(Session(userId), "race-key", new CreateApiKeyCommand { Description = "ci" }))));

        (await KeysOfAsync(userId)).ShouldBe(1L);
        outcomes.Count(o => o.Response != null).ShouldBeGreaterThanOrEqualTo(1);
        outcomes.Where(o => o.Response != null).Select(o => o.Response.Data.Id).Distinct().Count().ShouldBe(1);
        outcomes.Where(o => o.Error != null).ShouldAllBe(o => o.Error is IdempotentRequestInFlightException);
    }

    [Fact]
    public async Task ConcurrentReservations_OfOneClaim_AcquireExactlyOnce()
    {
        var claim = Claim("reserve-race");

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ReserveAsync(claim, TimeSpan.FromMinutes(5)))));

        outcomes.Count(o => o.Outcome == IdempotencyReservationOutcome.Acquired).ShouldBe(1);
        outcomes.Where(o => o.Outcome != IdempotencyReservationOutcome.Acquired).ShouldAllBe(o => o.Outcome == IdempotencyReservationOutcome.InFlight);
    }

    [Fact]
    public async Task ADeadReservation_IsTakenOverExactlyOnce_AndOtherSpacesAreOtherCalls()
    {
        var claim = Claim("dead");
        var dead = await ReserveAsync(claim, TimeSpan.FromSeconds(-1));

        var takeovers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => ReserveAsync(claim, TimeSpan.FromMinutes(5)))));
        var otherSpace = await ReserveAsync(claim with { SpaceId = claim.SpaceId + 1 }, TimeSpan.FromMinutes(5));

        takeovers.Count(o => o.Outcome == IdempotencyReservationOutcome.Acquired).ShouldBe(1);
        takeovers.Single(o => o.Outcome == IdempotencyReservationOutcome.Acquired).RecordId.ShouldBe(dead.RecordId);
        otherSpace.Outcome.ShouldBe(IdempotencyReservationOutcome.Acquired);
        otherSpace.RecordId.ShouldNotBe(dead.RecordId);
    }

    [Fact]
    public async Task DeadReservation_ThroughThePipe_RunsTheCommandAndCompletes()
    {
        var userId = await InsertUserAsync("crashed");
        await SendAsync(Session(userId), "after-crash", new CreateApiKeyCommand { Description = "ci" });
        await ExecuteSqlAsync("UPDATE idempotency_record SET status = 1, response_json = NULL, response_type = NULL, completed_date = NULL, locked_until = now() - interval '1 second'");

        var retried = await SendAsync(Session(userId), "after-crash", new CreateApiKeyCommand { Description = "ci" });

        retried.Data.ApiKey.ShouldNotBeNullOrEmpty("a dead reservation means the first call may never have finished: it runs again");
        (await KeysOfAsync(userId)).ShouldBe(2L);
        (await ScalarAsync<short>("SELECT status FROM idempotency_record")).ShouldBe((short)IdempotencyRecordStatus.Completed);
    }

    [Fact]
    public async Task AnOriginalThatFailsAfterItsRecordWasTakenOver_LeavesItToTheSuccessor_WhichCompletesAndReplays()
    {
        var claim = Claim("slow-original");
        var original = await ReserveAsync(claim, TimeSpan.FromSeconds(-1));
        var middle = await ReserveAsync(claim, TimeSpan.FromSeconds(-1));
        var successor = await ReserveAsync(claim, TimeSpan.FromMinutes(5));

        await ReleaseAsync(original);
        await ReleaseAsync(middle);
        await Run<IIdempotencyStore, IUnitOfWork>(async (store, unitOfWork) =>
        {
            store.Complete(successor.RecordId, "Test.Response", """{"answer":42}""");
            await unitOfWork.SaveChangesAsync();
        });
        var retried = await ReserveAsync(claim, TimeSpan.FromMinutes(5));

        (middle.Outcome, successor.Outcome).ShouldBe((IdempotencyReservationOutcome.Acquired, IdempotencyReservationOutcome.Acquired));
        (middle.TakenOverFrom, successor.TakenOverFrom).ShouldBe((original.LockedUntil, middle.LockedUntil), "each took the record over from the one before it");
        retried.Outcome.ShouldBe(IdempotencyReservationOutcome.Replay, "neither failed predecessor removed or reopened the record its successor holds");
        retried.ResponseJson.ShouldContain("42");
    }

    [Fact]
    public async Task Purge_DeletesRecordsOlderThanTheRetention_AndKeepsTheRest()
    {
        await ReserveAsync(Claim("old"), TimeSpan.FromMinutes(5));
        await ReserveAsync(Claim("recent"), TimeSpan.FromMinutes(5));
        await ExecuteSqlAsync("UPDATE idempotency_record SET created_date = now() - interval '25 hours' WHERE idempotency_key = 'old'");

        var response = await Run<IMediator, PurgeIdempotencyRecordsResponse>(m => m.SendAsync<PurgeIdempotencyRecordsCommand, PurgeIdempotencyRecordsResponse>(new PurgeIdempotencyRecordsCommand()));

        response.Data.Purged.ShouldBe(1);
        (await ScalarAsync<string>("SELECT string_agg(idempotency_key, ',') FROM idempotency_record")).ShouldBe("recent");
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-idempotency-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }

    private static IdempotencyClaim Claim(string key) => new(UserId: 900, ApiKeyId: 0, SpaceId: 1, MessageType: "Test.Command", Key: key, RequestHash: new string('a', 64));

    private Task ReleaseAsync(IdempotencyReservation reservation) => Run<IIdempotencyStore>(store => store.ReleaseAsync(new IdempotencyTicket(reservation.RecordId, reservation.LockedUntil, reservation.TakenOverFrom), CancellationToken.None));

    private Task<IdempotencyReservation> ReserveAsync(IdempotencyClaim claim, TimeSpan lockTimeout) => Run<IIdempotencyStore, IdempotencyReservation>(store => store.ReserveAsync(claim, lockTimeout, CancellationToken.None));

    private async Task<(CreateApiKeyResponse Response, Exception Error)> OutcomeAsync(DefaultHttpContext http, string key, CreateApiKeyCommand command)
    {
        try
        {
            return (await SendAsync(http, key, command), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    /// <summary>Sends <paramref name="command"/> through the real pipe in a scope of its own, inside an ambient HTTP request carrying <paramref name="key"/> (none when null).</summary>
    private async Task<CreateApiKeyResponse> SendAsync(DefaultHttpContext http, string key, CreateApiKeyCommand command)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();

        if (key != null) http.Request.Headers["Idempotency-Key"] = key;

        accessor.HttpContext = http;

        try
        {
            return await Run<IMediator, CreateApiKeyResponse>(m => m.SendAsync<CreateApiKeyCommand, CreateApiKeyResponse>(command));
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static DefaultHttpContext Session(int userId) => new() { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)) };

    private static DefaultHttpContext ApiKeyRequest(int userId, int apiKeyId) => new() { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, apiKeyId.ToString())], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme)) };

    private Task<long> KeysOfAsync(int userId) => ScalarAsync<long>($"SELECT count(*) FROM user_account_api_key WHERE user_account_id = {userId}");

    private Task<long> RecordsAsync() => ScalarAsync<long>("SELECT count(*) FROM idempotency_record");

    private Task<int> InsertUserAsync(string userName, bool isSystem = false) => ScalarAsync<int>($"INSERT INTO user_account (user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, created_date, last_modified_date) VALUES (@p, upper(@p), @p, 'x', false, {isSystem.ToString().ToLowerInvariant()}, now(), now()) RETURNING id", userName);

    private Task<T> ScalarAsync<T>(string sql, string p = null) => WithCommandAsync(sql, p, async command => (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T)));

    private Task ExecuteSqlAsync(string sql) => WithCommandAsync(sql, null, command => command.ExecuteNonQueryAsync());

    private Task<T> WithCommandAsync<T>(string sql, string p, Func<NpgsqlCommand, Task<T>> action) => Run<SquidDbContext, T>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);

        if (p != null) command.Parameters.AddWithValue("p", p);

        return await action(command);
    });
}
