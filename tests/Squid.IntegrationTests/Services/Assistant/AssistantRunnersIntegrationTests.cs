using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema for "My computer": a pairing code is spent once (even by racing requests) and never stored; a paired computer is found by its token's hash and is online while it is seen; a revoked one fails
/// its runs and rejects their approvals in one transaction; a conversation keeps the engine it started with; and the server's own claim never takes a run of a person's computer to answer it, whichever kinds of run are queued.
/// </summary>
public class AssistantRunnersIntegrationTests : IntegrationTestBase<AssistantRunnersIntegrationTests>
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const int Alice = 401;
    private const int Bob = 402;

    public AssistantRunnersIntegrationTests() : base("AssistantRunners", "squid_it_assistant_runners")
    {
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_conversation", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_runner", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_runner_pairing", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM plan_approval WHERE plan_id LIKE 'it-runner-%'", [], CancellationToken.None)).GetAwaiter().GetResult();
    }

    private Task<T> Runners<T>(Func<IAssistantRunnerStore, Task<T>> action) => Run<IAssistantRunnerStore, T>(action);

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private Task<string> TextAsync(string sql, params object[] values) => Run<AssistantDb, string>(async db => (await db.QueryAsync(sql, values, r => r.GetString(0), CancellationToken.None)).Single());

    private async Task<(string Code, string Token, AssistantRunnerRecord Runner)> PairedAsync(int userId = Alice, string name = "Mars's MacBook")
    {
        var code = AssistantRunnerCredentials.NewPairingCode();
        var token = AssistantRunnerCredentials.NewRunnerToken();

        await Runners(s => s.SavePairingAsync(userId, AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NormalizeCode(code)), CancellationToken.None));

        var runner = await Runners(s => s.RedeemPairingAsync(AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NormalizeCode(code)), Guid.NewGuid(), name, "darwin-arm64", "0.1.0", AssistantRunnerCredentials.Hash(token), CancellationToken.None));

        return (code, token, runner);
    }

    private static readonly AssistantEngineSelection NoEngine = AssistantEngineSelection.Builtin;

    private async Task<(AssistantConversationDto Conversation, AssistantRunDto Run)> LocalQueuedAsync(AssistantRunnerRecord runner, int userId = Alice, string text = "hello")
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, 1, null, new AssistantEngineSelection("local", runner.Id, "antigravity"), CancellationToken.None));
        var sent = await Conversations(s => s.SendAsync(conversation.Id, userId, text, CancellationToken.None));

        return (conversation, sent.Run);
    }

    private async Task<(AssistantConversationDto Conversation, AssistantRunDto Run)> BuiltinQueuedAsync(int userId = Alice, string text = "hello")
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, 1, null, CancellationToken.None));
        var sent = await Conversations(s => s.SendAsync(conversation.Id, userId, text, CancellationToken.None));

        return (conversation, sent.Run);
    }

    // ── Pairing ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task APairingCode_IsStoredAsAHash_ExpiresInTenMinutes_AndReplacesThePersonsEarlierOne()
    {
        var first = AssistantRunnerCredentials.Hash("AAAAAAAA");
        var second = AssistantRunnerCredentials.Hash("BBBBBBBB");

        var expires = await Runners(s => s.SavePairingAsync(Alice, first, CancellationToken.None));
        await Runners(s => s.SavePairingAsync(Alice, second, CancellationToken.None));

        (expires - DateTimeOffset.UtcNow).ShouldBeInRange(TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10.1));
        (await CountAsync("SELECT count(*) FROM assistant_runner_pairing WHERE user_id = $1", Alice)).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_runner_pairing WHERE code_hash = $1", second)).ShouldBe(1);
        (await Runners(s => s.RedeemPairingAsync(first, Guid.NewGuid(), "n", "p", "v", AssistantRunnerCredentials.Hash("t1"), CancellationToken.None))).ShouldBeNull("the earlier code stopped working");
    }

    [Fact]
    public async Task ACode_PairsOnce_AsThePersonWhoMadeIt_AndItsTokenIsFoundByHash()
    {
        var (code, token, runner) = await PairedAsync(Alice);

        runner.UserId.ShouldBe(Alice);
        runner.Name.ShouldBe("Mars's MacBook");
        runner.Online.ShouldBeTrue("pairing is a sign of life");
        (await Runners(s => s.RedeemPairingAsync(AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NormalizeCode(code)), Guid.NewGuid(), "again", "p", "v", AssistantRunnerCredentials.Hash("t2"), CancellationToken.None))).ShouldBeNull("a code works once");
        (await Runners(s => s.FindByTokenHashAsync(AssistantRunnerCredentials.Hash(token), CancellationToken.None))).Id.ShouldBe(runner.Id);
        (await Runners(s => s.FindByTokenHashAsync(AssistantRunnerCredentials.Hash("sqr_other"), CancellationToken.None))).ShouldBeNull();
        (await CountAsync("SELECT count(*) FROM assistant_runner WHERE token_hash = $1 AND token_hash <> $2", AssistantRunnerCredentials.Hash(token), token)).ShouldBe(1, "only the hash is stored");
        (await CountAsync("SELECT count(*) FROM assistant_runner_pairing WHERE code_hash = $1 AND used_date IS NOT NULL", AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NormalizeCode(code)))).ShouldBe(1);
    }

    [Fact]
    public async Task AnExpiredCode_PairsNothing()
    {
        var hash = AssistantRunnerCredentials.Hash("CCCCCCCC");

        await Runners(s => s.SavePairingAsync(Alice, hash, CancellationToken.None));
        await SqlAsync("UPDATE assistant_runner_pairing SET expires_at = now() - interval '1 second' WHERE code_hash = $1", hash);

        (await Runners(s => s.RedeemPairingAsync(hash, Guid.NewGuid(), "n", "p", "v", AssistantRunnerCredentials.Hash("t3"), CancellationToken.None))).ShouldBeNull();
        (await CountAsync("SELECT count(*) FROM assistant_runner")).ShouldBe(0);
    }

    [Fact]
    public async Task ManyRequestsWithOneCode_PairExactlyOneComputer()
    {
        var hash = AssistantRunnerCredentials.Hash("DDDDDDDD");

        await Runners(s => s.SavePairingAsync(Alice, hash, CancellationToken.None));

        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Runners(s => s.RedeemPairingAsync(hash, Guid.NewGuid(), $"n{i}", "p", "v", AssistantRunnerCredentials.Hash($"race-{i}"), CancellationToken.None))));

        attempts.Count(r => r != null).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_runner")).ShouldBe(1);
    }

    // ── Online, presence, list ──────────────────────────────────────────────

    [Fact]
    public async Task AComputer_IsOnlineWhileItWasSeenWithinAMinute_ByTheDatabasesClock()
    {
        var (_, _, runner) = await PairedAsync();

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '30 seconds' WHERE id = $1", runner.Id);
        (await Runners(s => s.FindAsync(runner.Id, CancellationToken.None))).Online.ShouldBeTrue();

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '61 seconds' WHERE id = $1", runner.Id);
        (await Runners(s => s.FindAsync(runner.Id, CancellationToken.None))).Online.ShouldBeFalse();

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = NULL WHERE id = $1", runner.Id);
        (await Runners(s => s.FindAsync(runner.Id, CancellationToken.None))).Online.ShouldBeFalse();
    }

    [Fact]
    public async Task ASignOfLife_IsWrittenAtMostEveryFewSeconds()
    {
        var (_, _, runner) = await PairedAsync();

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '2 seconds' WHERE id = $1", runner.Id);

        var before = await Runners(s => s.FindAsync(runner.Id, CancellationToken.None));

        await Run<IAssistantRunnerStore>(s => s.TouchAsync(runner.Id, CancellationToken.None));

        (await Runners(s => s.FindAsync(runner.Id, CancellationToken.None))).LastSeenDate.ShouldBe(before.LastSeenDate, "seen two seconds ago: nothing is written");

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '20 seconds' WHERE id = $1", runner.Id);
        await Run<IAssistantRunnerStore>(s => s.TouchAsync(runner.Id, CancellationToken.None));

        (await Runners(s => s.FindAsync(runner.Id, CancellationToken.None))).LastSeenDate.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(-5));
    }

    [Fact]
    public async Task Presence_StoresWhatTheComputerSays_AndNothingForARevokedOne()
    {
        var (_, _, runner) = await PairedAsync(Alice);
        var harnesses = AssistantRunnerHarnesses.Serialize([new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Version = "1.5.31", Ready = false, Action = AssistantRunnerHarnessActions.Check }]);

        (await Runners(s => s.UpdatePresenceAsync(runner.Id, "Renamed", "linux-x64", "0.2.0", harnesses, CancellationToken.None))).ShouldBeTrue();

        var stored = await Runners(s => s.FindAsync(runner.Id, CancellationToken.None));

        (stored.Name, stored.Platform, stored.Version).ShouldBe(("Renamed", "linux-x64", "0.2.0"));
        AssistantRunnerHarnesses.Find(stored.HarnessesJson, "antigravity").Version.ShouldBe("1.5.31");
        AssistantRunnerHarnesses.Find(stored.HarnessesJson, "antigravity").Action.ShouldBe("check");

        await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None));

        (await Runners(s => s.UpdatePresenceAsync(runner.Id, "x", "x", "x", "[]", CancellationToken.None))).ShouldBeFalse();
    }

    [Fact]
    public async Task List_IsThePersonsOwnLiveComputers_NewestFirst_WithAPageAndATotal()
    {
        var older = (await PairedAsync(Alice, "older")).Runner;
        await Task.Delay(20);
        var newer = (await PairedAsync(Alice, "newer")).Runner;
        var gone = (await PairedAsync(Alice, "gone")).Runner;
        await PairedAsync(Bob, "bobs");
        await Runners(s => s.RevokeAsync(gone.Id, Alice, CancellationToken.None));

        var page = await Runners(s => s.ListAsync(Alice, 0, 10, CancellationToken.None));
        var second = await Runners(s => s.ListAsync(Alice, 1, 1, CancellationToken.None));

        page.TotalCount.ShouldBe(2);
        page.Items.Select(r => r.Id).ShouldBe([newer.Id, older.Id]);
        second.Items.Select(r => r.Id).ShouldBe([older.Id]);
        second.TotalCount.ShouldBe(2);
    }

    [Fact]
    public async Task AnyActive_IsTrueOnlyWhileAComputerIsPairedAndNotRevoked()
    {
        (await Runners(s => s.AnyActiveAsync(CancellationToken.None))).ShouldBeFalse();

        var (_, _, runner) = await PairedAsync();

        (await Runners(s => s.AnyActiveAsync(CancellationToken.None))).ShouldBeTrue();

        await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None));

        (await Runners(s => s.AnyActiveAsync(CancellationToken.None))).ShouldBeFalse();
    }

    // ── Revoke ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Revoke_IsTheOwnersOnly_AndOnlyOnce()
    {
        var (_, token, runner) = await PairedAsync(Alice);

        (await Runners(s => s.RevokeAsync(runner.Id, Bob, CancellationToken.None))).ShouldBeFalse("another person's computer is not found");
        (await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None))).ShouldBeTrue();
        (await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None))).ShouldBeFalse();
        (await Runners(s => s.FindByTokenHashAsync(AssistantRunnerCredentials.Hash(token), CancellationToken.None))).Revoked.ShouldBeTrue("the token is still found, so it can be told it was revoked");
    }

    [Fact]
    public async Task Revoke_EndsEveryRunInProgress_AsRunnerRevoked_WithItsFinalEvents_AndRejectsTheApprovalsItWaitsFor_InOneTransaction()
    {
        var (_, _, runner) = await PairedAsync(Alice);
        var queued = await LocalQueuedAsync(runner);
        var waiting = await LocalQueuedAsync(runner);
        var finished = await LocalQueuedAsync(runner);
        var builtin = await BuiltinQueuedAsync();
        var planId = $"it-runner-{Guid.NewGuid():N}";

        await SqlAsync("UPDATE assistant_run SET status = 'AwaitingApproval', awaiting_plan_id = $2, awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + interval '10 minutes' WHERE id = $1", waiting.Run.Id, planId);
        await SqlAsync("UPDATE assistant_run SET status = 'Completed', finished_date = now() WHERE id = $1", finished.Run.Id);
        await SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', $3, 3, 'Squid assistant')", planId, Alice, waiting.Run.Id);

        (await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None))).ShouldBeTrue();

        foreach (var run in new[] { queued.Run, waiting.Run })
        {
            (await TextAsync("SELECT status || '/' || error_kind FROM assistant_run WHERE id = $1", run.Id)).ShouldBe("Failed/RunnerRevoked");
            (await Conversations(s => s.ListEventsAsync(run.Id, 0, 10, CancellationToken.None))).Select(e => e.Kind).ShouldBe([AssistantEventKinds.RunFailed, AssistantEventKinds.RunFinished]);
        }

        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 3", planId)).ShouldBe(1, "the plan it waited for can no longer be approved");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", finished.Run.Id)).ShouldBe("Completed");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", builtin.Run.Id)).ShouldBe("Queued", "a run of the built-in engine is not the computer's");
    }

    // ── The engine of a conversation ────────────────────────────────────────

    [Fact]
    public async Task AConversation_KeepsItsEngine_AndShowsTheComputerAndHarness()
    {
        var (_, _, runner) = await PairedAsync(Alice, "Mars's MacBook");

        await Runners(s => s.UpdatePresenceAsync(runner.Id, "Mars's MacBook", "darwin-arm64", "0.1.0", AssistantRunnerHarnesses.Serialize([new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Ready = true }]), CancellationToken.None));

        var local = await Conversations(s => s.CreateAsync(Alice, 1, "t", new AssistantEngineSelection("local", runner.Id, "antigravity"), CancellationToken.None));
        var builtin = await Conversations(s => s.CreateAsync(Alice, 1, "t", CancellationToken.None));

        local.Engine.ShouldBeEquivalentTo(new AssistantEngineDto { Kind = "local", RunnerId = runner.Id, RunnerName = "Mars's MacBook", Harness = "antigravity", HarnessName = "Antigravity", Online = true });
        builtin.Engine.ShouldBeEquivalentTo(new AssistantEngineDto { Kind = "builtin" });
        (await Conversations(s => s.FindAsync(local.Id, Alice, CancellationToken.None))).Engine.Kind.ShouldBe("local");
        (await Conversations(s => s.ListAsync(Alice, 1, 0, 10, CancellationToken.None))).Items.Select(c => c.Engine.Kind).Order().ShouldBe(["builtin", "local"]);

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '5 minutes' WHERE id = $1", runner.Id);

        (await Conversations(s => s.FindAsync(local.Id, Alice, CancellationToken.None))).Engine.Online.ShouldBe(false);
    }

    [Fact]
    public async Task ALegacyConversation_IsTheBuiltInOne_WithNoComputer()
    {
        var id = Guid.NewGuid();

        await SqlAsync("INSERT INTO assistant_conversation (id, user_id, space_id, title) VALUES ($1, $2, 1, 'old')", id, Alice);

        var found = await Conversations(s => s.FindAsync(id, Alice, CancellationToken.None));

        found.Engine.Kind.ShouldBe("builtin");
        found.Engine.RunnerId.ShouldBeNull();
    }

    // ── The server's claim never answers a run of a person's computer ──────

    [Fact]
    public async Task TheServersClaim_TakesTheBuiltInRun_AndLeavesTheComputersRunQueued_WhicheverWasFirst()
    {
        var (_, _, runner) = await PairedAsync();
        var local = await LocalQueuedAsync(runner);
        var builtin = await BuiltinQueuedAsync();

        var claimed = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        claimed.RunId.ShouldBe(builtin.Run.Id);
        claimed.Local.ShouldBeFalse();
        (await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None))).ShouldBeNull("nothing else is the server's to answer");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", local.Run.Id)).ShouldBe("Queued");
    }

    [Fact]
    public async Task TheServersClaim_WithTheBuiltInAssistantOff_LeavesItsRunsQueued()
    {
        await BuiltinQueuedAsync();

        (await Runs(r => r.TryClaimAsync("pod-a", Lease, includeBuiltin: false, CancellationToken.None))).ShouldBeNull();
        (await Runs(r => r.TryClaimAsync("pod-a", Lease, includeBuiltin: true, CancellationToken.None))).ShouldNotBeNull();
    }

    [Fact]
    public async Task TheServersClaim_TakesALocalRunOnlyToSettleItsApproval_Decided_OrToEndOneBeingCancelled()
    {
        var (_, _, runner) = await PairedAsync();
        var settling = await LocalQueuedAsync(runner);
        var cancelling = await LocalQueuedAsync(runner);
        var running = await LocalQueuedAsync(runner);

        await SqlAsync("UPDATE assistant_run SET attempt = 1, awaiting_plan_id = 'p-1', awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + interval '10 minutes' WHERE id = $1", settling.Run.Id);
        await SqlAsync("UPDATE assistant_run SET status = 'Cancelling', attempt = 1, lease_owner = 'runner:x', lease_until = now() - interval '1 second' WHERE id = $1", cancelling.Run.Id);
        await SqlAsync("UPDATE assistant_run SET status = 'Running', attempt = 1, lease_owner = 'runner:x', lease_until = now() - interval '1 second' WHERE id = $1", running.Run.Id);

        var first = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));
        var second = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));

        new[] { first.RunId, second.RunId }.Order().ShouldBe(new[] { settling.Run.Id, cancelling.Run.Id }.Order());
        first.Local.ShouldBeTrue();
        second.Local.ShouldBeTrue();
        (await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None))).ShouldBeNull("a local run that merely lost its lease is its runner's to take again, not the server's");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", running.Run.Id)).ShouldBe("Running");
    }

    [Fact]
    public async Task TheServersClaimOfALocalRun_ClearsItsTokenAndRaisesTheAttempt_SoNoHarnessCallsAgainstIt()
    {
        var (_, _, runner) = await PairedAsync();
        var local = await LocalQueuedAsync(runner);

        await SqlAsync("UPDATE assistant_run SET status = 'Queued', attempt = 1, run_token_hash = $2, awaiting_plan_id = 'p-2', awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + interval '10 minutes' WHERE id = $1", local.Run.Id, AssistantRunnerCredentials.Hash("sqt_old"));

        var claimed = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));

        claimed.Attempt.ShouldBe(2);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND run_token_hash IS NULL", local.Run.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task APersonWithTheMostComputers_CannotPairAnother_AndTheCodeIsNotSpent_UntilOneIsRemoved()
    {
        var first = await PairedAsync(Alice, "first");

        for (var i = 1; i < AssistantRunnerLimits.MaxRunnersPerUser; i++) await PairedAsync(Alice, $"computer {i}");

        (await Runners(s => s.CountActiveAsync(Alice, CancellationToken.None))).ShouldBe(20);

        var hash = AssistantRunnerCredentials.Hash("LIMITLIM");

        await Runners(s => s.SavePairingAsync(Alice, hash, CancellationToken.None));

        (await Runners(s => s.RedeemPairingAsync(hash, Guid.NewGuid(), "one too many", "p", "v", AssistantRunnerCredentials.Hash("t-too-many"), CancellationToken.None))).ShouldBeNull();
        (await CountAsync("SELECT count(*) FROM assistant_runner_pairing WHERE code_hash = $1 AND used_date IS NULL", hash)).ShouldBe(1, "the code was not spent");

        await Runners(s => s.RevokeAsync(first.Runner.Id, Alice, CancellationToken.None));

        (await Runners(s => s.RedeemPairingAsync(hash, Guid.NewGuid(), "room now", "p", "v", AssistantRunnerCredentials.Hash("t-room"), CancellationToken.None))).ShouldNotBeNull();
        (await Runners(s => s.CountActiveAsync(Alice, CancellationToken.None))).ShouldBe(20);
        (await Runners(s => s.CountActiveAsync(Bob, CancellationToken.None))).ShouldBe(0, "the limit is per person");
    }
}
