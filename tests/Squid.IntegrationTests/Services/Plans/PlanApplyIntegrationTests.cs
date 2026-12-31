using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.Plans;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.Plans;

namespace Squid.IntegrationTests.Services.Plans;

/// <summary>
/// Applying plans against real Postgres through the real Mediator pipe (space, authorization, unit of work, validation, the AI-agent gate,
/// idempotency, dry run), the real plan service, token codec, state stamps, applied-token ledger and event service. The binder is a fixture that
/// binds a body the way the API's binder does (references as typed placeholders); the API's own binder is driven over HTTP in the E2E tier.
/// </summary>
public class PlanApplyIntegrationTests : IntegrationTestBase<PlanApplyIntegrationTests>
{
    private const int Allowed = 7310;
    private const int Other = 7311;

    private static readonly RecordingCacheManager Cache = new();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public PlanApplyIntegrationTests() : base("PlanApply", "squid_it_plan_apply", Register)
    {
    }

    [Fact]
    public async Task Apply_RunsEveryOperationInOrder_ResolvingReferencesToEarlierResults_AndRecordsOnePlanAppliedEvent()
    {
        var lifecycle = await SeedAsync();
        var group = $"group-{Guid.NewGuid():N}";
        var operations = new List<PlanOperationDto> { CreateGroup("grp", group), CreateProject("proj", lifecycle, $"proj-{Guid.NewGuid():N}"), RenameProject("rename", lifecycle, "renamed") };

        var plan = await PreviewAsync(operations);
        var result = await ApplyAsync(Apply(plan, operations));

        result.Status.ShouldBe(PlanApplyStatus.Applied, Errors(result));
        result.Operations.Select(o => (o.Ref, o.Status)).ShouldBe([("grp", PlanOperationStatus.Applied), ("proj", PlanOperationStatus.Applied), ("rename", PlanOperationStatus.Applied)]);
        var groupId = await ScalarAsync<int>($"SELECT id FROM project_group WHERE name = '{group}'");
        (await ScalarAsync<string>($"SELECT name || ':' || project_group_id FROM project WHERE project_group_id = {groupId}")).ShouldBe($"renamed:{groupId}", "the project was created in the new group, then renamed, each through its own reference");
        var recorded = await ScalarAsync<string>("SELECT references_json::text FROM event WHERE category = 25 ORDER BY id DESC LIMIT 1");
        recorded.ShouldContain(Payload(plan).Id);
        recorded.ShouldContain("\"Status\": \"Applied\"");
    }

    [Fact]
    public async Task EachOperation_ReservesAKeyOfItsOwn_NeverTheKeyOfTheApplyCall_AndARetryWithThatKeyReplaysTheResult()
    {
        var lifecycle = await SeedAsync();
        var operations = new List<PlanOperationDto> { CreateGroup("grp", $"group-{Guid.NewGuid():N}"), CreateProject("proj", lifecycle, $"proj-{Guid.NewGuid():N}") };
        var plan = await PreviewAsync(operations);
        var key = $"apply-{Guid.NewGuid():N}";

        var first = await ApplyAsync(Apply(plan, operations), idempotencyKey: key);
        var retried = await ApplyAsync(Apply(plan, operations), idempotencyKey: key);

        var planId = Payload(plan).Id;
        (await QueryAsync($"SELECT message_type FROM idempotency_record WHERE idempotency_key = '{key}'")).ShouldBe([typeof(ApplyPlanCommand).FullName], "only the apply call reserves the caller's key");
        (await QueryAsync($"SELECT idempotency_key FROM idempotency_record WHERE idempotency_key LIKE 'plan:{planId}:%' ORDER BY idempotency_key")).ShouldBe([PlanService.OperationIdempotencyKey(planId, 0), PlanService.OperationIdempotencyKey(planId, 1)]);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE message_type = '{PostgresAppliedPlans.MessageType}' AND idempotency_key = '{planId}'")).ShouldBe(1);
        retried.Status.ShouldBe(first.Status);
        retried.Operations.Select(o => o.Status).ShouldBe(first.Operations.Select(o => o.Status));
        (await ScalarAsync<long>($"SELECT count(*) FROM project_group WHERE name = '{operations[0].Body!.Value.GetProperty("projectGroup").GetProperty("name").GetString()}'")).ShouldBe(1, "the retry replayed the result; nothing ran twice");
    }

    [Fact]
    public async Task ARegistrationWithASecretInput_Applies_AndNeitherIdempotencyRecordNorTheEventHoldsTheSecret()
    {
        await SeedAsync();
        var (name, proxyPassword) = ($"ssh-{Guid.NewGuid():N}", $"proxy-{Guid.NewGuid():N}");
        var operations = new List<PlanOperationDto> { Op("target", "Machine_CreateSshRegistration", new { machineName = name, host = "10.0.0.11", proxyType = 1, proxyHost = "proxy.example", proxyPort = 3128, proxyUsername = "squid", proxyPassword, spaceId = 1 }) };
        var plan = await PreviewAsync(operations);
        var key = $"apply-{Guid.NewGuid():N}";

        var applied = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = Payload(plan).Id; c.ConfirmationMethod = "harness-prompt"; }), idempotencyKey: key);

        applied.Status.ShouldBe(PlanApplyStatus.Applied, Errors(applied));
        (await ScalarAsync<long>($"SELECT count(*) FROM machine WHERE name = '{name}'")).ShouldBe(1L);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key IN ('{key}', '{PlanService.OperationIdempotencyKey(Payload(plan).Id, 0)}') AND status = 2")).ShouldBe(2L);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record r WHERE position('{proxyPassword}' in r::text) > 0")).ShouldBe(0L, "neither the operation's record nor the apply call's may hold the secret");
        (await ScalarAsync<long>($"SELECT count(*) FROM event e WHERE position('{proxyPassword}' in e::text) > 0")).ShouldBe(0L);
    }

    [Fact]
    public async Task OfTwoConcurrentApplies_NoOperationRunsTwice_AndApplyingAgainResumesByReplaying()
    {
        await SeedAsync();
        var operations = new List<PlanOperationDto> { CreateEnvironment("env", $"env-{Guid.NewGuid():N}") };
        var plan = await PreviewAsync(operations);

        var outcomes = await Task.WhenAll(TryApplyAsync(Apply(plan, operations)), TryApplyAsync(Apply(plan, operations)));
        var again = await ApplyAsync(Apply(plan, operations), idempotencyKey: $"fresh-{Guid.NewGuid():N}");

        outcomes.ShouldAllBe(o => o is ApplyPlanResultDto || o is PlanApplyInProgressException, string.Join("; ", outcomes));
        outcomes.Count(o => o is ApplyPlanResultDto).ShouldBeGreaterThanOrEqualTo(1);
        again.Status.ShouldBe(PlanApplyStatus.Applied);
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE name = '{Name(operations[0])}'")).ShouldBe(1, "a second apply waits or replays; it never runs an operation again");
        (await ScalarAsync<string>("SELECT references_json->>'Resumed' FROM event WHERE category = 25 ORDER BY id DESC LIMIT 1")).ShouldBe("true");
    }

    [Fact]
    public async Task APlanStoppedByATransientFailure_IsResumedByApplyingItAgain_ReplayingWhatRan_AndRunningTheRest()
    {
        await SeedAsync();
        var (renamed, target) = (await InsertEnvironmentAsync(), await InsertEnvironmentAsync());
        var (newName, last) = ($"renamed-{Guid.NewGuid():N}", $"last-{Guid.NewGuid():N}");
        var operations = new List<PlanOperationDto> { Op("rename", "Environment_Update", new { name = newName, slug = newName, spaceId = 1 }, new { id = renamed }), Op("touch", "Environment_Update", new { name = $"touched-{Guid.NewGuid():N}", slug = $"touched-{Guid.NewGuid():N}", spaceId = 1 }, new { id = target }), CreateEnvironment("last", last) };
        var plan = await PreviewAsync(operations);
        await FailNextUpdateOnceAsync(target);

        var stopped = await ApplyAsync(Apply(plan, operations));
        var stampAfterFirstRun = await ScalarAsync<string>($"SELECT last_modified_date::text FROM environment WHERE id = {renamed}");
        var resumed = await ApplyAsync(Apply(plan, operations));

        stopped.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Failed, PlanOperationStatus.NotRun], Errors(stopped));
        resumed.Status.ShouldBe(PlanApplyStatus.Applied, Errors(resumed) + " (a resumed plan must not see its own first operation as a drift)");
        resumed.Operations[0].Data.ShouldNotBeNull("the first operation answers its first result again");
        (await ScalarAsync<string>($"SELECT name || ' ' || last_modified_date::text FROM environment WHERE id = {renamed}")).ShouldBe($"{newName} {stampAfterFirstRun}", "the operation that ran is replayed, not run again");
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE name = '{last}'")).ShouldBe(1);
        (await ScalarAsync<string>($"SELECT string_agg(references_json->>'Status' || ':' || (references_json->>'Resumed'), ',' ORDER BY id) FROM event WHERE category = 25 AND references_json->>'PlanId' = '{Payload(plan).Id}'")).ShouldBe("PartiallyApplied:false,Applied:true");
    }

    [Theory]
    [InlineData(false)]   // nothing completed: the whole state is checked against the token
    [InlineData(true)]    // the first operation completed: what the rest name is checked against the state the token was taken with
    public async Task AResourceAnOperationStillToRunNames_ChangedSinceTheTokenWasTaken_IsADriftOnResume(bool firstCompletes)
    {
        await SeedAsync();
        var (renamed, failing, later) = (await InsertEnvironmentAsync(), await InsertEnvironmentAsync(), await InsertEnvironmentAsync());
        var operations = new List<PlanOperationDto> { Rename("touch", failing), Rename("later", later) };
        if (firstCompletes) operations.Insert(0, Rename("rename", renamed));
        var plan = await PreviewAsync(operations);
        await FailNextUpdateOnceAsync(failing);

        var stopped = await ApplyAsync(Apply(plan, operations));
        await ExecuteSqlAsync($"UPDATE environment SET last_modified_date = last_modified_date + interval '1 second' WHERE id = {later}");
        var resumed = await TryApplyAsync(Apply(plan, operations));

        stopped.Status.ShouldBe(firstCompletes ? PlanApplyStatus.PartiallyApplied : PlanApplyStatus.Failed, Errors(stopped));
        resumed.ShouldBeOfType<PlanDriftedException>("an operation that never ran must not run against a resource changed under the plan");
    }

    [Fact]
    public async Task AResourceACompletedOperationChanged_IsNotADriftForALaterOperationNamingItToo()
    {
        await SeedAsync();
        var (twice, failing) = (await InsertEnvironmentAsync(), await InsertEnvironmentAsync());
        var operations = new List<PlanOperationDto> { Rename("first", twice), Rename("touch", failing), Rename("again", twice) };
        var plan = await PreviewAsync(operations);
        await FailNextUpdateOnceAsync(failing);

        var stopped = await ApplyAsync(Apply(plan, operations));
        var resumed = await TryApplyAsync(Apply(plan, operations));

        stopped.Status.ShouldBe(PlanApplyStatus.PartiallyApplied, Errors(stopped));
        resumed.ShouldBeOfType<ApplyPlanResultDto>("the plan itself changed that resource: it is no drift").Status.ShouldBe(PlanApplyStatus.Applied);
    }

    [Fact]
    public async Task AnApplyThatRanPastItsLock_LosesTheTokenToTheResumer_AndCanNeitherHoldNorFinishIt()
    {
        var payload = new PlanTokenPayload { Id = $"lock{Guid.NewGuid():N}"[..22], UserId = Allowed, SpaceId = 1, RequestHash = new string('d', 64) };

        await Run<SquidDbContext>(async db =>
        {
            var slow = new PostgresAppliedPlans(db, new Squid.Core.Settings.Idempotency.IdempotencySetting { LockTimeout = TimeSpan.FromMinutes(5) });
            var resumer = new PostgresAppliedPlans(db, new Squid.Core.Settings.Idempotency.IdempotencySetting { LockTimeout = TimeSpan.FromMinutes(5) });

            var slowLock = await slow.TryTakeAsync(payload, [], CancellationToken.None);
            (await resumer.TryResumeAsync(payload, CancellationToken.None)).ShouldBeNull("the slow apply still holds its lock");
            await ExecuteSqlAsync($"UPDATE idempotency_record SET locked_until = now() - interval '1 second' WHERE idempotency_key = '{payload.Id}'");
            var resumerLock = await resumer.TryResumeAsync(payload, CancellationToken.None);

            resumerLock.ShouldNotBeNull("the lock expired, so the plan may be resumed");
            (await slow.HoldAsync(payload, slowLock!.Value, CancellationToken.None)).ShouldBeNull("the slow apply learns it lost the token");
            (await slow.FinishAsync(payload, slowLock.Value, CancellationToken.None)).ShouldBeFalse("and cannot mark it finished under the resumer");
            (await resumer.HoldAsync(payload, resumerLock!.Value, CancellationToken.None)).ShouldNotBeNull();
        });

        (await ScalarAsync<short>($"SELECT status FROM idempotency_record WHERE idempotency_key = '{payload.Id}'")).ShouldBe((short)Squid.Message.Enums.Idempotency.IdempotencyRecordStatus.InProgress, "the resumer still runs the plan");
    }

    [Fact]
    public async Task ResumingIsOnlyForTheSameCallerAndRequest_BeforeTheTokenExpires()
    {
        await SeedAsync();
        var operations = new List<PlanOperationDto> { CreateEnvironment("env", $"env-{Guid.NewGuid():N}") };
        var plan = await PreviewAsync(operations);
        await ApplyAsync(Apply(plan, operations));
        var expired = CurrentScope.Resolve<PlanTokenCodec>().Issue(Reissued(Payload(plan), DateTimeOffset.UtcNow.AddMinutes(-1)));

        (await TryApplyAsync(Apply(plan, operations), userId: Other)).ShouldBeOfType<PlanTokenInvalidException>();
        (await TryApplyAsync(Apply(plan, [CreateEnvironment("env", "changed")]))).ShouldBeOfType<PlanRequestMismatchException>();
        (await TryApplyAsync(Apply(plan, operations, c => c.Token = expired))).ShouldBeOfType<PlanExpiredException>();
    }

    [Fact]
    public async Task APlanNamingApply_IsBlockedAtPreview_AndRefusedAtApplyWithoutDisturbingThePlanAroundIt()
    {
        await SeedAsync();
        var after = $"after-{Guid.NewGuid():N}";
        var inner = new List<PlanOperationDto> { CreateEnvironment("inner", $"inner-{Guid.NewGuid():N}") };
        var operations = new List<PlanOperationDto> { Op("nested", "Plan_Apply", new { token = "sqp1.x", spaceId = 1, operations = inner }), CreateEnvironment("after", after) };

        var preview = await TryPreviewAsync(operations);
        var forged = CurrentScope.Resolve<PlanTokenCodec>().Issue(Forged(operations));
        var applied = await ApplyAsync(Apply(new PlanDto { Token = forged }, operations));

        preview.Operations[0].Blockers.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.OperationNotPlannable);
        preview.Token.ShouldBeNull();
        applied.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Failed, PlanOperationStatus.NotRun]);
        applied.Operations[0].Errors.ShouldHaveSingleItem().Message.ShouldContain("cannot apply another plan");
        (await ScalarAsync<string>($"SELECT references_json->>'PlanId' FROM event WHERE category = 25 ORDER BY id DESC LIMIT 1")).ShouldBe(Payload(new PlanDto { Token = forged }).Id, "the event names the plan around it, not one an operation tried to apply");
    }

    [Fact]
    public async Task ARetryThatTookOverARecordPastItsLock_GivesItBackOnFailure_SoTheOriginalStillCompletesIt()
    {
        var store = CurrentScope.Resolve<Squid.Core.Services.Idempotency.IIdempotencyStore>();
        var claim = new Squid.Message.Models.Idempotency.IdempotencyClaim(Allowed, 0, 1, typeof(ApplyPlanCommand).FullName, $"slow-{Guid.NewGuid():N}", new string('c', 64));

        var original = await store.ReserveAsync(claim, TimeSpan.FromMilliseconds(300), CancellationToken.None);
        await Task.Delay(500);
        var retry = await store.ReserveAsync(claim, TimeSpan.FromMinutes(5), CancellationToken.None);
        await store.ReleaseAsync(new Squid.Message.Models.Idempotency.IdempotencyTicket(retry.RecordId, retry.LockedUntil, retry.TakenOverFrom), CancellationToken.None);

        retry.Outcome.ShouldBe(Squid.Message.Enums.Idempotency.IdempotencyReservationOutcome.Acquired);
        retry.TakenOverFrom.ShouldBe(original.LockedUntil);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE id = {original.RecordId} AND locked_until = '{original.LockedUntil:O}'::timestamptz")).ShouldBe(1, "the failed retry gave the record back as the original held it");

        await store.ReleaseAsync(new Squid.Message.Models.Idempotency.IdempotencyTicket(original.RecordId, original.LockedUntil), CancellationToken.None);

        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE id = {original.RecordId}")).ShouldBe(0, "the original lets go of its own record");
    }

    [Fact]
    public async Task AResourceChangedSincePreview_IsADrift_NothingRuns_AndTheTokenStaysUnused()
    {
        await SeedAsync();
        var environment = await ScalarAsync<int>("SELECT id FROM environment ORDER BY id DESC LIMIT 1");
        var operations = new List<PlanOperationDto> { Op("upd", "Environment_Update", new { name = "drifted", slug = $"drifted-{Guid.NewGuid():N}", spaceId = 1 }, new { id = environment }) };
        var plan = await PreviewAsync(operations);
        await ExecuteSqlAsync($"UPDATE environment SET last_modified_date = last_modified_date + interval '1 second' WHERE id = {environment}");
        var before = await SnapshotAsync();

        var drifted = await TryApplyAsync(Apply(plan, operations));

        drifted.ShouldBeOfType<PlanDriftedException>();
        (await SnapshotAsync()).ShouldBe(before, "a refused apply writes nothing: no resource, no event, no taken token");
    }

    [Fact]
    public async Task AHighPlan_IsRefusedUntilConfirmed_WithItsSummary_ThenAppliesAndRecordsHowItWasConfirmed()
    {
        await SeedAsync();
        var doomed = await InsertEnvironmentAsync();
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {doomed}");
        var operations = new List<PlanOperationDto> { Op("drop", "Environment_Delete", new { ids = new[] { doomed }, spaceId = 1 }) };
        var plan = await PreviewAsync(operations);
        var before = await SnapshotAsync();

        var unconfirmed = await TryApplyAsync(Apply(plan, operations));
        var wrongPlan = await TryApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = "another-plan"; c.ConfirmationMethod = "harness-prompt"; }));

        (await SnapshotAsync()).ShouldBe(before, "an unconfirmed apply leaves the token unused and writes nothing");
        var confirmation = unconfirmed.ShouldBeOfType<PlanConfirmationRequiredException>().Confirmation;
        confirmation.PlanId.ShouldBe(Payload(plan).Id);
        confirmation.Risk.ShouldBe(ChangeRisk.High);
        confirmation.Operations.ShouldHaveSingleItem().Summary.ShouldNotBeNullOrWhiteSpace();
        confirmation.Operations[0].Targets.Select(t => (t.Kind, t.Id, t.Found)).ShouldBe([(ResourceKind.Environment, doomed, true)], "what is confirmed is read by the server");
        confirmation.Operations[0].RiskReasons.Select(r => (r.Code, r.EnvironmentId)).ShouldBe([(PlanRiskReasonDto.ProtectedEnvironment, (int?)doomed)], "the protected environment it deletes is named, as the server sees it now");
        wrongPlan.ShouldBeOfType<PlanConfirmationRequiredException>("a confirmation names the plan it confirms");

        var applied = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = confirmation.PlanId; c.ConfirmationMethod = "harness-prompt"; }));

        applied.Status.ShouldBe(PlanApplyStatus.Applied);
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {doomed}")).ShouldBe(0);
        (await ScalarAsync<string>("SELECT references_json::text FROM event WHERE category = 25 ORDER BY id DESC LIMIT 1")).ShouldContain("\"ConfirmationMethod\": \"harness-prompt\"");
    }

    // What an MCP apply does to the database: it sends the key derived from its token (McpIdempotencyKeys) through the MCP entry. The unconfirmed
    // first attempt leaves no idempotency record, so the resend reuses the key; the resend runs once, a retry of it replays, and the event says
    // the plan came through MCP and was confirmed by resend.
    [Fact]
    public async Task AnMcpApply_WithTheKeyDerivedFromItsToken_LeavesNoRecordUntilConfirmed_RunsOnce_AndRecordsTheMcpOriginAndMethod()
    {
        await SeedAsync();
        var doomed = await InsertEnvironmentAsync();
        var operations = new List<PlanOperationDto> { Op("drop", "Environment_Delete", new { ids = new[] { doomed }, spaceId = 1 }) };
        var plan = await PreviewAsync(operations);
        var key = McpIdempotencyKeys.DefaultFor(plan.Token);
        var planId = Payload(plan).Id;

        (await TryApplyAsync(Apply(plan, operations), idempotencyKey: key, entry: CallerOrigin.Mcp)).ShouldBeOfType<PlanConfirmationRequiredException>();
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{key}'")).ShouldBe(0, "a refused apply gives its key back");

        var first = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "resend"; }), idempotencyKey: key, entry: CallerOrigin.Mcp);
        var retried = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "resend"; }), idempotencyKey: key, entry: CallerOrigin.Mcp);

        first.Status.ShouldBe(PlanApplyStatus.Applied);
        (retried.PlanId, retried.Status).ShouldBe((first.PlanId, first.Status), "the retry answers the stored result");
        retried.Operations.Select(o => (o.Ref, o.Status)).ShouldBe(first.Operations.Select(o => (o.Ref, o.Status)));
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {doomed}")).ShouldBe(0);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{key}'")).ShouldBe(1);
        (await ScalarAsync<string>($"SELECT origin::text || ':' || (references_json->>'Origin') || ':' || (references_json->>'ConfirmationMethod') FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("2:Mcp:resend", "one event: the retry replayed and recorded nothing");
    }

    [Fact]
    public async Task AFailure_StopsThePlan_KeepsWhatWasApplied_AndReportsTheFailedAndNotRunOperations()
    {
        await SeedAsync();
        var kept = $"kept-{Guid.NewGuid():N}";
        var never = $"never-{Guid.NewGuid():N}";
        var operations = new List<PlanOperationDto> { CreateEnvironment("env", kept), Op("bad", "Environment_Update", new { name = "x", slug = $"x-{Guid.NewGuid():N}", spaceId = 1 }, new { id = new JsonObject { ["$ref"] = "env", ["path"] = "/environment/nope" } }), CreateEnvironment("after", never) };
        var plan = await PreviewAsync(operations);

        var result = await ApplyAsync(Apply(plan, operations));

        result.Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        result.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Failed, PlanOperationStatus.NotRun]);
        result.Operations[0].Data.ShouldNotBeNull();
        result.Operations[1].Errors.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.InvalidReference);
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE name IN ('{kept}', '{never}')")).ShouldBe(1, "no compensation, and nothing after the failure ran");
        (await ScalarAsync<string>("SELECT references_json::text FROM event WHERE category = 25 ORDER BY id DESC LIMIT 1")).ShouldContain("\"Status\": \"PartiallyApplied\"");
    }

    [Fact]
    public async Task AnOperationTheDatabaseRefuses_FailsAlone_ItsUnsavedChangesAreDiscarded_AndThePlanStillRecordsItsEvent()
    {
        await SeedAsync();
        var first = $"first-{Guid.NewGuid():N}";
        var tooLong = new string('x', 300);
        var operations = new List<PlanOperationDto> { CreateEnvironment("env", first), Op("long", "Environment_Create", new { name = tooLong, slug = $"long-{Guid.NewGuid():N}", spaceId = 1 }) };
        var plan = await PreviewAsync(operations);

        var result = await ApplyAsync(Apply(plan, operations));

        result.Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        result.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Failed]);
        result.Operations[1].Errors.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.Rejected);
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE name IN ('{first}', '{tooLong}')")).ShouldBe(1);
        (await ScalarAsync<string>("SELECT references_json::text FROM event WHERE category = 25 ORDER BY id DESC LIMIT 1")).ShouldContain(Payload(plan).Id, customMessage: "the refused insert must not ride along with the event's save");
    }

    [Fact]
    public async Task ARequestOtherThanThePreviewed_OrAnotherCaller_IsRefusedBeforeAnythingRuns()
    {
        await SeedAsync();
        var operations = new List<PlanOperationDto> { CreateEnvironment("env", $"env-{Guid.NewGuid():N}") };
        var plan = await PreviewAsync(operations);
        var changed = new List<PlanOperationDto> { CreateEnvironment("env", $"other-{Guid.NewGuid():N}") };
        var before = await SnapshotAsync();

        (await TryApplyAsync(Apply(plan, changed))).ShouldBeOfType<PlanRequestMismatchException>();
        (await TryApplyAsync(Apply(plan, operations, c => c.SpaceId = 2))).ShouldBeOfType<PlanTokenInvalidException>();
        (await TryApplyAsync(Apply(plan, operations), userId: Other)).ShouldBeOfType<PlanTokenInvalidException>();
        (await TryApplyAsync(Apply(plan, operations), credential: Credential.UserKey)).ShouldBeOfType<PlanTokenInvalidException>("a session's plan is not applied with an API key");
        (await TryApplyAsync(Apply(plan, operations, c => c.Token = Tampered(plan.Token)))).ShouldBeOfType<PlanTokenInvalidException>();
        (await SnapshotAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task TriggerWithProjectRefAndConcreteProtectedEnvironment_SurfacesDetailsAndProtectedRiskAndApplies()
    {
        var lifecycle = await SeedAsync();
        await EnsureAllowedUserAccountAsync();
        var protectedEnvId = await Run<SquidDbContext, int>(async db =>
        {
            var env = new Squid.Core.Persistence.Entities.Deployments.Environment
            {
                SpaceId = 1, Name = "Production", Slug = $"prod-{Guid.NewGuid():N}", IsProtected = true
            };
            db.Add(env);
            await db.SaveChangesAsync();
            return env.Id;
        });

        var operations = new List<PlanOperationDto>
        {
            CreateGroup("grp", $"grp-{Guid.NewGuid():N}"),
            CreateProject("proj", lifecycle, $"proj-{Guid.NewGuid():N}"),
            Op("trg", "ProjectTrigger_Create", new
            {
                spaceId = 1,
                projectId = new JsonObject { ["$ref"] = "proj", ["path"] = "/id" },
                name = "Prod Auto Deploy",
                triggerType = ProjectTriggerTypes.DeploymentTarget,
                actionType = ProjectTriggerActions.AutoDeploy,
                configuration = new { schemaVersion = 1, environmentIds = new[] { protectedEnvId }, tags = new[] { "web" } }
            })
        };

        var plan = await PreviewAsync(operations, entry: CallerOrigin.Mcp);

        plan.Risk.ShouldBe(ChangeRisk.High);
        plan.Operations[2].RiskReasons.ShouldContain(r => r.Code == PlanRiskReasonDto.ProtectedEnvironment && r.EnvironmentId == protectedEnvId);
        plan.Operations[2].Details.ShouldContain(d => d.Contains("Prod Auto Deploy"));
        plan.Operations[2].Details.ShouldContain(d => d.Contains("Production"));

        var planId = Payload(plan).Id;
        var applied = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "resend"; }), entry: CallerOrigin.Mcp);

        applied.Status.ShouldBe(PlanApplyStatus.Applied, Errors(applied));
        applied.Operations[2].Status.ShouldBe(PlanOperationStatus.Applied);
    }

    [Fact]
    public async Task TriggerWithEnvRefResolvingToProtectedEnvironment_StopsForReconfirmationEvenOnHighPlan()
    {
        var lifecycle = await SeedAsync();
        await EnsureAllowedUserAccountAsync();
        var projectId = 0;
        var protectedEnvId = 0;
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var env = await builder.CreateEnvironmentAsync($"Production-{Guid.NewGuid():N}");
            env.IsProtected = true;
            var group = await builder.CreateProjectGroupAsync($"g-{Guid.NewGuid():N}");
            var varSet = await builder.CreateVariableSetAsync();
            var project = await builder.CreateProjectAsync(varSet.Id, 0, group.Id, lifecycle);
            await unitOfWork.SaveChangesAsync();
            projectId = project.Id;
            protectedEnvId = env.Id;
        });

        // Step 0 updates the already-protected environment (returning its id as a $ref); step 1 creates a trigger
        // referencing that environment via $ref, so preview did not see the protected environment on step 1.
        var operations = new List<PlanOperationDto>
        {
            Rename("env", protectedEnvId),
            Op("trg", "ProjectTrigger_Create", new
            {
                spaceId = 1,
                projectId,
                name = "Hidden Prod Trigger",
                triggerType = ProjectTriggerTypes.DeploymentTarget,
                actionType = ProjectTriggerActions.AutoDeploy,
                configuration = new
                {
                    schemaVersion = 1,
                    environmentIds = new object[] { new JsonObject { ["$ref"] = "env", ["path"] = "/environment/id" } }
                }
            })
        };

        var plan = await PreviewAsync(operations, entry: CallerOrigin.Mcp);

        plan.Risk.ShouldBe(ChangeRisk.High);
        plan.Operations[1].RiskReasons.ShouldBeEmpty();

        var planId = Payload(plan).Id;
        var applied = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "resend"; }), entry: CallerOrigin.Mcp);

        applied.Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        applied.Operations[1].Status.ShouldBe(PlanOperationStatus.Failed);
        var error = applied.Operations[1].Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(PlanConfirmationRequiredException.ErrorKind);
        error.Message.ShouldContain($"id {protectedEnvId}");
        error.Message.ShouldContain("replace the reference with the concrete environment id");
    }

    private async Task EnsureAllowedUserAccountAsync()
    {
        if (await ScalarAsync<long>($"SELECT count(*) FROM user_account WHERE id = {Allowed}") > 0) return;

        await ExecuteSqlAsync($"INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, must_change_password, created_date, created_by, last_modified_date, last_modified_by) VALUES ({Allowed}, 'plan-user', 'PLAN-USER', 'Plan User', '', false, false, false, now(), 0, now(), 0)");
    }

    // One whole character of the signature changed (its last character also carries padding bits a decoder ignores).
    private static string Tampered(string token) => token[..^10] + (token[^10] == 'A' ? 'B' : 'A') + token[^9..];

    // ── Operations ──────────────────────────────────────────────────────────

    private static PlanOperationDto CreateGroup(string reference, string name) => Op(reference, "ProjectGroup_Create", new { projectGroup = new { name, slug = name, description = "", spaceId = 1 } });

    private static PlanOperationDto CreateProject(string reference, int lifecycle, string name) => Op(reference, "Project_Create", new { project = new { name, slug = name, lifecycleId = lifecycle, json = "{}", spaceId = 1, projectGroupId = new JsonObject { ["$ref"] = "grp", ["path"] = "/id" } } });

    private static PlanOperationDto RenameProject(string reference, int lifecycle, string name) => Op(reference, "Project_Update", new { project = new { name, slug = $"{name}-{Guid.NewGuid():N}", lifecycleId = lifecycle, json = "{}", spaceId = 1, projectGroupId = new JsonObject { ["$ref"] = "grp", ["path"] = "/id" } } }, new { id = new JsonObject { ["$ref"] = "proj", ["path"] = "/id" } });

    private static PlanOperationDto Rename(string reference, int environmentId) => Op(reference, "Environment_Update", new { name = $"{reference}-{Guid.NewGuid():N}", slug = $"{reference}-{Guid.NewGuid():N}", spaceId = 1 }, new { id = environmentId });

    private static PlanOperationDto CreateEnvironment(string reference, string name) => Op(reference, "Environment_Create", new { name, slug = name, spaceId = 1 });

    private static PlanOperationDto Op(string reference, string operationId, object body, object routeValues = null) => new()
    {
        Ref = reference,
        OperationId = operationId,
        Body = JsonSerializer.SerializeToElement(body, Web),
        RouteValues = routeValues == null ? null : JsonSerializer.SerializeToElement(routeValues, Web).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
    };

    private static string Errors(ApplyPlanResultDto result) => string.Join("; ", result.Operations.SelectMany(o => o.Errors.Select(e => $"{o.Ref}: {e.Code} {e.Field} {e.Message}")));

    private static string Name(PlanOperationDto operation) => operation.Body!.Value.GetProperty("name").GetString();

    private static ApplyPlanCommand Apply(PlanDto plan, List<PlanOperationDto> operations, Action<ApplyPlanCommand> change = null)
    {
        var command = new ApplyPlanCommand { SpaceId = 1, Token = plan.Token, Operations = operations };

        change?.Invoke(command);

        return command;
    }

    private PlanTokenPayload Payload(PlanDto plan) => CurrentScope.Resolve<PlanTokenCodec>().Read(plan.Token, DateTimeOffset.UtcNow);

    private static PlanTokenPayload Reissued(PlanTokenPayload payload, DateTimeOffset expiresAt) => new() { Id = payload.Id, UserId = payload.UserId, ApiKeyId = payload.ApiKeyId, SpaceId = payload.SpaceId, RequestHash = payload.RequestHash, StateFingerprint = payload.StateFingerprint, Risk = payload.Risk, RequiresConfirmation = payload.RequiresConfirmation, Operations = payload.Operations, IssuedAt = payload.IssuedAt, ExpiresAt = expiresAt.ToUnixTimeSeconds() };

    // A token the preview would never issue (it blocks applying a plan), signed as the server signs one: what the apply does if one ever gets through.
    private PlanTokenPayload Forged(List<PlanOperationDto> operations) => new() { Id = $"forged{Guid.NewGuid():N}"[..22], UserId = Allowed, SpaceId = 1, RequestHash = CurrentScope.Resolve<PlanRequestHash>().Of(1, operations), StateFingerprint = StateFingerprint.Of([]), Risk = ChangeRisk.Low, Operations = operations.Count, IssuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() };

    // ── Fixture binder: a body as the API binds it, references as typed placeholders, and the "id" route value ─────

    private sealed record Operation(Type Message, string Method, Type Response);

    private static readonly Dictionary<string, Operation> Operations = new()
    {
        ["ProjectGroup_Create"] = new(typeof(CreateProjectGroupCommand), "POST", typeof(CreateProjectGroupResponse)),
        ["Project_Create"] = new(typeof(CreateProjectCommand), "POST", typeof(CreateProjectResponse)),
        ["Project_Update"] = new(typeof(UpdateProjectCommand), "PUT", typeof(UpdateProjectResponse)),
        ["Environment_Create"] = new(typeof(CreateEnvironmentCommand), "POST", typeof(CreateEnvironmentResponse)),
        ["Environment_Update"] = new(typeof(UpdateEnvironmentCommand), "PUT", typeof(UpdateEnvironmentResponse)),
        ["Environment_Delete"] = new(typeof(DeleteEnvironmentsCommand), "DELETE", typeof(DeleteEnvironmentsResponse)),
        ["Machine_CreateSshRegistration"] = new(typeof(RegisterSshCommand), "POST", typeof(RegisterMachineResponse)),
        ["ProjectTrigger_Create"] = new(typeof(CreateProjectTriggerCommand), "POST", typeof(CreateProjectTriggerResponse)),
        ["Plan_Apply"] = new(typeof(ApplyPlanCommand), "POST", typeof(ApplyPlanResponse))
    };

    private sealed class BodyBinder : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation)
        {
            var target = Operations[operation.OperationId];
            var sites = new List<PlanReferenceSite>();
            var body = PlanReferences.WithPlaceholders(JsonNode.Parse(operation.Body!.Value.GetRawText()), target.Message, string.Empty, sites);
            var message = body.Deserialize(target.Message, Web)!;

            if (operation.RouteValues?.TryGetValue("id", out var id) == true) message.GetType().GetProperty("Id")!.SetValue(message, RouteId(id, sites));

            return new BoundOperation(message, target.Method, target.Response, [], sites);
        }

        private static int RouteId(JsonElement id, List<PlanReferenceSite> sites)
        {
            if (!PlanReferences.TryReference(JsonSerializer.SerializeToNode(id), out var reference, out var path)) return id.GetInt32();

            sites.Add(new PlanReferenceSite("/id", reference, path));

            return 0;
        }
    }

    // ── Drivers ─────────────────────────────────────────────────────────────

    public enum Credential { Session, UserKey }

    private Task<PlanDto> PreviewAsync(List<PlanOperationDto> operations, CallerOrigin? entry = null) => AsCallerAsync(new CallerSetup(Allowed, Credential.Session, null, entry), async () =>
    {
        var response = await Run<IMediator, CreatePlanResponse>(m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(new CreatePlanRequest { SpaceId = 1, Operations = operations }), builder => AsCaller(builder, Allowed));

        response.Data.Token.ShouldNotBeNull(string.Join("; ", response.Data.Operations.SelectMany(o => o.Blockers).Select(b => $"{b.Code}: {b.Message}")));

        return response.Data;
    });

    private Task<PlanDto> TryPreviewAsync(List<PlanOperationDto> operations) => AsCallerAsync(Allowed, Credential.Session, null, async () => (await Run<IMediator, CreatePlanResponse>(m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(new CreatePlanRequest { SpaceId = 1, Operations = operations }), builder => AsCaller(builder, Allowed))).Data);

    private Task<ApplyPlanResultDto> ApplyAsync(ApplyPlanCommand command, int userId = Allowed, Credential credential = Credential.Session, string idempotencyKey = null, CallerOrigin? entry = null) => AsCallerAsync(new CallerSetup(userId, credential, idempotencyKey, entry), async () =>
    {
        var response = await Run<IMediator, ApplyPlanResponse>(m => m.SendAsync<ApplyPlanCommand, ApplyPlanResponse>(command), builder => AsCaller(builder, userId));

        return response.Data;
    });

    private async Task<object> TryApplyAsync(ApplyPlanCommand command, int userId = Allowed, Credential credential = Credential.Session, string idempotencyKey = null, CallerOrigin? entry = null)
    {
        try
        {
            return await ApplyAsync(command, userId, credential, idempotencyKey, entry);
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // Entry: the AI-agent entry the request came in through (the MCP endpoint sets Mcp), as AiAgentEntryMetadata sets it on HttpContext.Features.
    private sealed record CallerSetup(int UserId, Credential Credential, string IdempotencyKey, CallerOrigin? Entry = null);

    private Task<T> AsCallerAsync<T>(int userId, Credential credential, string idempotencyKey, Func<Task<T>> action) => AsCallerAsync(new CallerSetup(userId, credential, idempotencyKey), action);

    private async Task<T> AsCallerAsync<T>(CallerSetup setup, Func<Task<T>> action)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(Identity(setup.Credential, setup.UserId)) };

        if (setup.IdempotencyKey != null) http.Request.Headers["Idempotency-Key"] = setup.IdempotencyKey;

        if (setup.Entry is { } entry) http.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(entry));

        accessor.HttpContext = http;

        try
        {
            return await action();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static ClaimsIdentity Identity(Credential credential, int userId) => credential == Credential.Session
        ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)
        : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, "802"), new Claim(SquidClaimTypes.ApiKeyKind, "User")], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private static void AsCaller(ContainerBuilder builder, int userId)
    {
        builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
        builder.RegisterInstance<IOperationBinder>(new BodyBinder()).SingleInstance();
    }

    private sealed class Caller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"plan-applier-{id}";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-plan-apply-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }

    // ── World ───────────────────────────────────────────────────────────────

    /// <summary>A lifecycle and an environment, and the caller's role in space 1 (every permission but system administration); answers the lifecycle.</summary>
    private async Task<int> SeedAsync()
    {
        var lifecycle = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);

            lifecycle = (await builder.CreateLifecycleAsync($"Lifecycle {Guid.NewGuid():N}")).Id;
            await builder.CreateEnvironmentAsync($"Staging {Guid.NewGuid():N}");
        });

        await GrantAsync();

        return lifecycle;
    }

    private async Task<int> InsertEnvironmentAsync()
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => id = (await new TestDataBuilder(repository, unitOfWork).CreateEnvironmentAsync($"Doomed {Guid.NewGuid():N}")).Id);

        return id;
    }

    // Fails the next update of the environment once, as a transient fault would: a sequence is not rolled back with the failed statement.
    private async Task FailNextUpdateOnceAsync(int environmentId)
    {
        var name = $"plan_fail_{environmentId}_{Guid.NewGuid():N}";

        await ExecuteSqlAsync($"CREATE SEQUENCE {name}");
        await ExecuteSqlAsync($"CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN IF nextval('{name}') = 1 THEN RAISE EXCEPTION 'transient fault'; END IF; RETURN NEW; END $f$");
        await ExecuteSqlAsync($"CREATE TRIGGER {name} BEFORE UPDATE ON environment FOR EACH ROW WHEN (OLD.id = {environmentId}) EXECUTE FUNCTION {name}()");
    }

    private async Task GrantAsync()
    {
        if (await ScalarAsync<long>($"SELECT count(*) FROM team_member WHERE user_id = {Allowed}") > 0) return;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = new UserRole { Name = "Everything but system administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var team = new Team { Name = "plan-apply-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = Allowed });
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = Other });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });
        });
    }

    // ── Database ────────────────────────────────────────────────────────────

    /// <summary>Every row of every table but the replica heartbeat's (a background timer writes it) and the plan approvals' (a refused apply records its pending approval), as text.</summary>
    private async Task<SortedDictionary<string, string>> SnapshotAsync()
    {
        var tables = await QueryAsync("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' AND table_name NOT IN ('server_replica', 'plan_approval') ORDER BY table_name");
        var sql = string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{t}', count(*)::text || ':' || md5(coalesce(string_agg(x::text, '|' ORDER BY x::text), '')) FROM \"{t}\" x"));

        return await WithConnectionAsync(async connection =>
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            var values = new SortedDictionary<string, string>();

            while (await reader.ReadAsync()) values[reader.GetString(0)] = reader.GetString(1);

            return values;
        });
    }

    private Task<List<string>> QueryAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();

        while (await reader.ReadAsync()) values.Add(reader.GetString(0));

        return values;
    });

    private Task<T> ScalarAsync<T>(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);

        return (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T));
    });

    private Task ExecuteSqlAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });

    private Task<T> WithConnectionAsync<T>(Func<NpgsqlConnection, Task<T>> action) => Run<SquidDbContext, T>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();

        return await action(connection);
    });
}
