using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Secrets;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Secrets;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Secrets;
using Squid.Message.Enums.Secrets;
using Squid.Message.Models.Secrets;
using Squid.Message.Requests.Secrets;
using Squid.Message.Constants;

namespace Squid.IntegrationTests.Services.Secrets;

/// <summary>
/// Secret slots against real Postgres: the migration is repeatable and has no foreign keys; a slot is asked for pending and bound to its target;
/// only its owner reads it or enters its value, through the real Mediator pipe, and the value is stored encrypted (no column holds it); only the
/// caller who asked (same person, key, space and target) can use it, one plan only even when plans race, and the plan that took it gets it again
/// (a resumed plan); an expired or used slot takes no value; a generated value is made once per plan and field; a plan that applied clears its
/// values; a person cannot have too many waiting; expired slots are purged after a plan token's lifetime.
/// </summary>
public class SecretSlotIntegrationTests : IntegrationTestBase<SecretSlotIntegrationTests>
{
    private const string MigrationScript = "20261204_add_secret_slot.sql";
    private const string KindMigrationScript = "20261206_add_secret_slot_kind.sql";
    private const string Value = "slot-integration-value-42";

    private static readonly RecordingCacheManager Cache = new();
    private static readonly SecretSlotCaller Agent = new(9100, 77);
    private static readonly SecretSlotTarget Target = new("UpdateVariableSetCommand", "/variables/0/value", "{\"ID\":12}", new string('a', 64), "Update a variable set (id 12): variables/0/value of 'DbPassword'");

    public SecretSlotIntegrationTests() : base("SecretSlots", "squid_it_secret_slots", Register)
    {
    }

    [Fact]
    public async Task Migration_IsRepeatable_AndHasNoForeignKeys()
    {
        await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));

        (await ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conrelid = 'secret_slot'::regclass AND contype = 'f'")).ShouldBe(0L);
    }

    [Fact]
    public async Task AskedSlot_IsPending_BoundToItsTarget_WithAnUnguessableId_AndExpiresInFifteenMinutes()
    {
        var slot = await AskAsync();

        slot.State.ShouldBe(SecretSlotState.Pending);
        slot.Id.Length.ShouldBe(32);
        slot.Target.ShouldBe(Target.Description);
        (slot.ExpiresAt - slot.CreatedDate).ShouldBe(TimeSpan.FromMinutes(15));
        (await ScalarAsync<string>($"SELECT state || '|' || target_message || '|' || target_field || '|' || target_route_values FROM secret_slot WHERE id = '{slot.Id}'")).ShouldBe($"{(short)SecretSlotState.Pending}|UpdateVariableSetCommand|/variables/0/value|{{\"ID\":12}}");
    }

    [Fact]
    public async Task TheOwner_EntersTheValue_ThroughThePipe_StoredEncrypted_NeverAnswered()
    {
        var slot = await AskAsync();

        var saved = await SendAsync(Agent.UserId, new SaveSecretSlotValueCommand { SlotId = slot.Id, Value = Value });

        saved.Data.State.ShouldBe(SecretSlotState.Filled);
        (await ScalarAsync<long>("SELECT count(*) FROM secret_slot s WHERE position(@p in s::text) > 0", Value)).ShouldBe(0L, "no column may hold the value");
        (await ScalarAsync<string>($"SELECT encrypted_value FROM secret_slot WHERE id = '{slot.Id}'")).ShouldStartWith("SQUID_ENCRYPTED");
        (await RequestAsync(Agent.UserId, slot.Id)).Data.Target.ShouldBe(Target.Description);
    }

    [Fact]
    public async Task SomeoneElse_CannotReadNorFillIt_AndLearnsNothing()
    {
        var slot = await AskAsync();

        await Should.ThrowAsync<SecretSlotNotFoundException>(() => RequestAsync(Agent.UserId + 1, slot.Id));
        await Should.ThrowAsync<SecretSlotNotFoundException>(() => SendAsync(Agent.UserId + 1, new SaveSecretSlotValueCommand { SlotId = slot.Id, Value = Value }));
        await Should.ThrowAsync<SecretSlotNotFoundException>(() => RequestAsync(Agent.UserId, "no-such-slot"));
        (await ScalarAsync<short>($"SELECT state FROM secret_slot WHERE id = '{slot.Id}'")).ShouldBe((short)SecretSlotState.Pending);
    }

    [Fact]
    public async Task OnlyTheCallerWhoAsked_InTheSameSpace_ForTheSameTarget_TakesTheValue_Once_AndThePlanThatTookItGetsItAgain()
    {
        var slot = await FilledAsync();

        (await TakeAsync(Use(slot.Id, "plan-a") with { Caller = new SecretSlotCaller(Agent.UserId, 0) })).ShouldBeNull("the person's own session is not the key that asked");
        (await TakeAsync(Use(slot.Id, "plan-a") with { SpaceId = 2 })).ShouldBeNull("another space");
        (await TakeAsync(Use(slot.Id, "plan-a") with { Target = Target with { Field = "/variables/1/value" } })).ShouldBeNull("another field");
        (await TakeAsync(Use(slot.Id, "plan-a") with { Target = Target with { RouteValues = "{\"id\":13}" } })).ShouldBeNull("another variable set");
        (await TakeAsync(Use(slot.Id, "plan-a") with { Target = Target with { Message = "CreateCertificateCommand" } })).ShouldBeNull("another operation");
        (await TakeAsync(Use(slot.Id, "plan-a") with { Target = Target with { BodyDigest = new string('b', 64) } })).ShouldBeNull("the same operation sent somewhere else");
        (await TakeAsync(Use(slot.Id, "plan-a"))).ShouldBe(Value);
        (await TakeAsync(Use(slot.Id, "plan-b"))).ShouldBeNull("a used slot serves no other plan");
        (await TakeAsync(Use(slot.Id, "plan-a"))).ShouldBe(Value, "a resumed plan replays the operation that used it");
        (await ScalarAsync<string>($"SELECT state || ':' || consumed_by_plan_id FROM secret_slot WHERE id = '{slot.Id}'")).ShouldBe($"{(short)SecretSlotState.Consumed}:plan-a");
    }

    // Two plans racing for one slot: the conditional update lets exactly one of them take it.
    [Fact]
    public async Task PlansRacingForOneSlot_ExactlyOneTakesIt()
    {
        var slot = await FilledAsync();

        var taken = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => TakeAsync(Use(slot.Id, $"plan-{i}")))));

        taken.Count(v => v == Value).ShouldBe(1);
        taken.Count(v => v == null).ShouldBe(7);
    }

    [Fact]
    public async Task AnExpiredSlot_TakesNoValue_AndServesNoPlan()
    {
        var slot = await FilledAsync();
        var pending = await AskAsync();

        await ExecuteSqlAsync($"UPDATE secret_slot SET expires_at = now() - interval '1 second' WHERE id IN ('{slot.Id}', '{pending.Id}')");

        (await TakeAsync(Use(slot.Id, "plan-a"))).ShouldBeNull();
        (await IsUsableAsync(Use(slot.Id, "plan-a"))).ShouldBeFalse();
        await Should.ThrowAsync<SecretSlotClosedException>(() => SendAsync(Agent.UserId, new SaveSecretSlotValueCommand { SlotId = pending.Id, Value = Value }));
    }

    // Made on the first use and read back after: a resumed plan sends the very same value, another plan gets its own.
    [Fact]
    public async Task AGeneratedValue_IsMadeOnce_StoredEncrypted_AndTheSameOnEveryUseOfThatPlan()
    {
        var id = SecretSlotService.GeneratedId("plan-g", 0, "/body/variables/0/value");

        var first = await GenerateAsync(Use(id, "plan-g"));
        var again = await GenerateAsync(Use(id, "plan-g"));
        var other = await GenerateAsync(Use(SecretSlotService.GeneratedId("plan-h", 0, "/body/variables/0/value"), "plan-h"));

        first.Length.ShouldBe(43, "32 random bytes, base64url");
        again.ShouldBe(first);
        other.ShouldNotBe(first);
        (await ScalarAsync<long>("SELECT count(*) FROM secret_slot s WHERE position(@p in s::text) > 0", first)).ShouldBe(0L);
        (await ScalarAsync<string>($"SELECT state || ':' || consumed_by_plan_id FROM secret_slot WHERE id = '{id}'")).ShouldBe($"{(short)SecretSlotState.Consumed}:plan-g");
        (await GenerateAsync(Use(id, "plan-g") with { Caller = new SecretSlotCaller(Agent.UserId + 1, 0) })).ShouldBeNull("another caller never reads it");
    }

    [Fact]
    public async Task ReleasingAPlan_ClearsTheValuesItUsed_Only()
    {
        var used = await FilledAsync();
        var untouched = await FilledAsync();

        await TakeAsync(Use(used.Id, "plan-r"));
        await Run<ISecretSlotService>(slots => slots.ReleaseValuesAsync("plan-r", CancellationToken.None));

        (await ScalarAsync<long>($"SELECT count(*) FROM secret_slot WHERE id = '{used.Id}' AND encrypted_value IS NULL")).ShouldBe(1L);
        (await ScalarAsync<long>($"SELECT count(*) FROM secret_slot WHERE id = '{untouched.Id}' AND encrypted_value IS NOT NULL")).ShouldBe(1L);
        (await TakeAsync(Use(used.Id, "plan-r"))).ShouldBeNull("nothing is left to resume with");
    }

    // Counted and inserted under one lock on the person: however many asks race, a key never gets past its limit, nor a person past theirs.
    [Fact]
    public async Task TheLimits_PerKeyAndPerPerson_HoldEvenWhenAsksRace()
    {
        var asked = await RaceAsksAsync(new SecretSlotCaller(9200, 1), 30);

        asked.ShouldBe(SecretSlotSetting.DefaultMaxPendingPerKey, "one key");
        (await RaceAsksAsync(new SecretSlotCaller(9200, 2), 30)).ShouldBe(SecretSlotSetting.DefaultMaxPendingPerKey, "another key of the same person has its own room");
        (await RaceAsksAsync(new SecretSlotCaller(9200, 3), 30)).ShouldBe(SecretSlotSetting.DefaultMaxPendingPerUser - 2 * SecretSlotSetting.DefaultMaxPendingPerKey, "the person's limit");

        await ExecuteSqlAsync("UPDATE secret_slot SET expires_at = now() - interval '1 second' WHERE user_id = 9200");
        (await AskAsync(new SecretSlotCaller(9200, 1))).State.ShouldBe(SecretSlotState.Pending, "expired slots no longer count");
    }

    // The value is saved by one conditional update: a save racing a plan that takes the slot never undoes the take nor changes what it took.
    [Fact]
    public async Task ASaveRacingATake_NeverChangesWhatThePlanTook()
    {
        for (var round = 0; round < 10; round++)
        {
            var slot = await FilledAsync();

            var take = Task.Run(() => TakeAsync(Use(slot.Id, $"plan-{round}")));
            var save = Task.Run(() => TrySaveAsync(slot.Id, $"changed-{round}"));
            var taken = await take;

            await save;

            taken.ShouldNotBeNull();
            (await ScalarAsync<short>($"SELECT state FROM secret_slot WHERE id = '{slot.Id}'")).ShouldBe((short)SecretSlotState.Consumed, "a save never reopens a slot a plan took");
            (await StoredValueAsync(slot.Id)).ShouldBe(taken, "what is stored is what the plan took: a save after the take changed nothing");
        }
    }

    [Fact]
    public async Task AUsedSlot_TakesNoNewValue()
    {
        var slot = await FilledAsync();

        await TakeAsync(Use(slot.Id, "plan-u"));

        await Should.ThrowAsync<SecretSlotClosedException>(() => SendAsync(Agent.UserId, new SaveSecretSlotValueCommand { SlotId = slot.Id, Value = "another" }));
        (await StoredValueAsync(slot.Id)).ShouldBe(Value);
    }

    [Fact]
    public async Task Purge_DeletesSlotsExpiredLongerThanAPlanTokensLifetime_WithTheirValues()
    {
        var old = await FilledAsync();
        var recent = await FilledAsync();

        await ExecuteSqlAsync($"UPDATE secret_slot SET expires_at = now() - interval '30 minutes' WHERE id = '{old.Id}'");
        await ExecuteSqlAsync($"UPDATE secret_slot SET expires_at = now() - interval '5 minutes' WHERE id = '{recent.Id}'");

        var response = await Run<IMediator, PurgeSecretSlotsResponse>(m => m.SendAsync<PurgeSecretSlotsCommand, PurgeSecretSlotsResponse>(new PurgeSecretSlotsCommand()));

        response.Data.Purged.ShouldBeGreaterThanOrEqualTo(1);
        (await ScalarAsync<long>($"SELECT count(*) FROM secret_slot WHERE id = '{old.Id}'")).ShouldBe(0L);
        (await ScalarAsync<long>($"SELECT count(*) FROM secret_slot WHERE id = '{recent.Id}'")).ShouldBe(1L);
    }

    // ── Reveal slots ────────────────────────────────────────────────────────

    [Fact]
    public async Task KindMigration_IsRepeatable_AndEveryExistingSlotIsAFillSlot()
    {
        var slot = await AskAsync();

        await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, KindMigrationScript)));

        (await ScalarAsync<short>($"SELECT kind FROM secret_slot WHERE id = '{slot.Id}'")).ShouldBe((short)SecretSlotKind.Fill);
        (await RequestAsync(Agent.UserId, slot.Id)).Data.Kind.ShouldBe(SecretSlotKind.Fill);
    }

    [Fact]
    public async Task AKeptValue_IsStoredEncrypted_WithItsChange_AndItsOwnerRevealsIt_Once()
    {
        var slot = await KeepAsync(Value);

        (slot.Kind, slot.State).ShouldBe((SecretSlotKind.Reveal, SecretSlotState.Filled));
        (await ScalarAsync<long>("SELECT count(*) FROM secret_slot s WHERE position(@p in s::text) > 0", Value)).ShouldBe(0L, "no column may hold the value");
        (await RequestAsync(Agent.UserId, slot.Id)).Data.Kind.ShouldBe(SecretSlotKind.Reveal);

        var revealed = await RevealAsync(Agent.UserId, slot.Id);

        (revealed.Data.Value, revealed.Data.Slot.State).ShouldBe((Value, SecretSlotState.Consumed));
        (await ScalarAsync<string>($"SELECT (encrypted_value IS NULL)::text FROM secret_slot WHERE id = '{slot.Id}'")).ShouldBe("true", "a shown value is gone");
        (await ScalarAsync<long>($"SELECT count(*) FROM event WHERE category = 32 AND user_id = {Agent.UserId}")).ShouldBeGreaterThanOrEqualTo(1L, "a reveal is audited");
        await Should.ThrowAsync<SecretRevealClosedException>(() => RevealAsync(Agent.UserId, slot.Id));
    }

    [Fact]
    public async Task OnlyItsOwner_RevealsIt_AndAFillSlotRevealsNothing()
    {
        var kept = await KeepAsync(Value);
        var filled = await FilledAsync();

        await Should.ThrowAsync<SecretSlotNotFoundException>(() => RevealAsync(Agent.UserId + 1, kept.Id));
        await Should.ThrowAsync<SecretSlotNotFoundException>(() => RevealAsync(Agent.UserId, filled.Id));
        (await RevealAsync(Agent.UserId, kept.Id)).Data.Value.ShouldBe(Value);
    }

    [Fact]
    public async Task AnExpiredValue_IsNeverShown()
    {
        var slot = await KeepAsync(Value);

        await ExecuteSqlAsync($"UPDATE secret_slot SET expires_at = now() - interval '1 minute' WHERE id = '{slot.Id}'");

        await Should.ThrowAsync<SecretRevealClosedException>(() => RevealAsync(Agent.UserId, slot.Id));
    }

    [Fact]
    public async Task TwoRevealsAtOnce_ShowItOnce()
    {
        var slot = await KeepAsync(Value);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            try { return (await RevealAsync(Agent.UserId, slot.Id)).Data.Value; }
            catch (SecretRevealClosedException) { return null; }
        })));

        outcomes.Count(v => v == Value).ShouldBe(1);
    }

    [Fact]
    public async Task AKeptValue_IsNeverFilledOverNorTakenByAPlan()
    {
        var slot = await KeepAsync(Value);
        var use = new SecretSlotUse(slot.Id, Agent, 1, Target, "plan-r");

        await Should.ThrowAsync<SecretSlotClosedException>(() => SendAsync(Agent.UserId, new SaveSecretSlotValueCommand { SlotId = slot.Id, Value = "another" }));
        (await TakeAsync(use)).ShouldBeNull();
        (await IsUsableAsync(use)).ShouldBeFalse();
        (await RevealAsync(Agent.UserId, slot.Id)).Data.Value.ShouldBe(Value);
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-secret-slots-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }

    private static SecretSlotUse Use(string slotId, string planId) => new(slotId, Agent, 1, Target, planId);

    private Task<SecretSlotDto> AskAsync(SecretSlotCaller caller = null) => Run<ISecretSlotService, SecretSlotDto>(slots => slots.AskAsync(caller ?? Agent, new SecretSlotAsk(1, "DB password", "the app's database", Target), CancellationToken.None));

    private async Task<SecretSlotDto> FilledAsync()
    {
        var slot = await AskAsync();

        await SendAsync(Agent.UserId, new SaveSecretSlotValueCommand { SlotId = slot.Id, Value = Value });

        return slot;
    }

    // As the reveal step keeps it: within the unit of work of the call, saved with it.
    private async Task<SecretSlotDto> KeepAsync(string value)
    {
        SecretSlotDto slot = null;

        await Run<ISecretSlotService, IUnitOfWork>(async (slots, unitOfWork) =>
        {
            slot = await slots.KeepForRevealAsync(Agent, new SecretSlotAsk(1, "API key", "made by the agent", Target), value, CancellationToken.None);

            await unitOfWork.SaveChangesAsync();
        });

        return slot;
    }

    private Task<RevealSecretSlotValueResponse> RevealAsync(int userId, string slotId) => AsUserAsync(userId, () => Run<IMediator, RevealSecretSlotValueResponse>(m => m.SendAsync<RevealSecretSlotValueCommand, RevealSecretSlotValueResponse>(new RevealSecretSlotValueCommand { SlotId = slotId })));

    private Task<string> TakeAsync(SecretSlotUse use) => Run<ISecretSlotService, string>(slots => slots.TakeValueAsync(use, CancellationToken.None));

    private Task<string> GenerateAsync(SecretSlotUse use) => Run<ISecretSlotService, string>(slots => slots.GenerateValueAsync(use, CancellationToken.None));

    private async Task<int> RaceAsksAsync(SecretSlotCaller caller, int asks)
    {
        var outcomes = await Task.WhenAll(Enumerable.Range(0, asks).Select(_ => Task.Run(async () =>
        {
            try
            {
                await AskAsync(caller);
                return true;
            }
            catch (SecretSlotLimitReachedException)
            {
                return false;
            }
        })));

        return outcomes.Count(asked => asked);
    }

    private async Task TrySaveAsync(string slotId, string value)
    {
        try
        {
            await Run<ISecretSlotService>(slots => slots.SaveValueAsync(slotId, Agent.UserId, value, CancellationToken.None));
        }
        catch (SecretSlotClosedException)
        {
        }
    }

    private async Task<string> StoredValueAsync(string slotId)
    {
        var stored = await ScalarAsync<string>($"SELECT encrypted_value FROM secret_slot WHERE id = '{slotId}'");

        return await Run<Squid.Core.Services.Security.IAtRestSecretProtector, string>(protector => protector.UnprotectAsync(stored, SecretSlotService.KdfScope));
    }

    private Task<bool> IsUsableAsync(SecretSlotUse use) => Run<ISecretSlotService, bool>(slots => slots.IsUsableAsync(use, CancellationToken.None));

    private Task<SaveSecretSlotValueResponse> SendAsync(int userId, SaveSecretSlotValueCommand command) => AsUserAsync(userId, () => Run<IMediator, SaveSecretSlotValueResponse>(m => m.SendAsync<SaveSecretSlotValueCommand, SaveSecretSlotValueResponse>(command)));

    private Task<GetSecretSlotResponse> RequestAsync(int userId, string slotId) => AsUserAsync(userId, () => Run<IMediator, GetSecretSlotResponse>(m => m.RequestAsync<GetSecretSlotRequest, GetSecretSlotResponse>(new GetSecretSlotRequest { SlotId = slotId })));

    private async Task<T> AsUserAsync<T>(int userId, Func<Task<T>> call)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();

        accessor.HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)) };

        try
        {
            return await call();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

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
