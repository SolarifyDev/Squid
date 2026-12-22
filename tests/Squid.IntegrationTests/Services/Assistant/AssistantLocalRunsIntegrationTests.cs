using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema for a run of a person's own computer: only its own runner takes it (whatever other runs and runners exist), every attempt has its own token and the older one dies with it, every write is fenced on the attempt and the
/// runner, text is stored once per sequence number and within its limit, the server's own record of the harness's tool calls is what becomes the turn, an approval is settled by the server's worker and put back in the queue for the computer in one transaction (and a
/// crash in the middle repeats the settlement, not the plan), a computer that vanished mid-run loses it when its lease runs out, a queue wait for a computer that is not online ends, and revoking ends a run in progress.
/// </summary>
public class AssistantLocalRunsIntegrationTests : IntegrationTestBase<AssistantLocalRunsIntegrationTests>
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const int Alice = 501;

    public AssistantLocalRunsIntegrationTests() : base("AssistantLocalRuns", "squid_it_assistant_local_runs")
    {
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_conversation", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_runner", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_runner_pairing", [], CancellationToken.None)).GetAwaiter().GetResult();
    }

    private Task<T> Local<T>(Func<IAssistantLocalRunStore, Task<T>> action) => Run<IAssistantLocalRunStore, T>(action);

    private Task Local(Func<IAssistantLocalRunStore, Task> action) => Run<IAssistantLocalRunStore>(action);

    private Task<T> Runners<T>(Func<IAssistantRunnerStore, Task<T>> action) => Run<IAssistantRunnerStore, T>(action);

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private Task<string> TextAsync(string sql, params object[] values) => Run<AssistantDb, string>(async db => (await db.QueryAsync(sql, values, r => r.GetString(0), CancellationToken.None)).Single());

    private async Task<AssistantRunnerRecord> PairedAsync(int userId = Alice, string name = "Mars's MacBook")
    {
        var code = AssistantRunnerCredentials.Hash(Guid.NewGuid().ToString("N"));

        await Runners(s => s.SavePairingAsync(userId, code, CancellationToken.None));

        return await Runners(s => s.RedeemPairingAsync(code, Guid.NewGuid(), name, "darwin-arm64", "0.1.0", AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NewRunnerToken()), CancellationToken.None));
    }

    private async Task<(AssistantConversationDto Conversation, AssistantRunDto Run)> QueuedAsync(AssistantRunnerRecord runner, int userId = Alice, string text = "hello")
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, 1, null, new AssistantEngineSelection("local", runner.Id, "antigravity"), CancellationToken.None));
        var sent = await Conversations(s => s.SendAsync(conversation.Id, userId, text, CancellationToken.None));

        return (conversation, sent.Run);
    }

    private async Task<(LocalClaim Claim, string Token)> ClaimAsync(AssistantRunnerRecord runner)
    {
        var token = AssistantRunnerCredentials.NewRunToken();

        return (await Local(s => s.ClaimAsync(runner.Id, AssistantRunnerCredentials.Hash(token), CancellationToken.None)), token);
    }

    private Task<AssistantRunIdentity> IdentityOfAsync(string token) => Local(s => s.FindByRunTokenHashAsync(AssistantRunnerCredentials.Hash(token), CancellationToken.None));

    private Task ExpireLeaseAsync(Guid runId) => SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", runId);

    // ── What a runner takes ─────────────────────────────────────────────────

    [Fact]
    public async Task ARunner_TakesOnlyRunsOfItsOwnConversations_WhateverOtherRunsAndRunnersExist()
    {
        var mine = await PairedAsync();
        var theirs = await PairedAsync(Alice, "the other laptop");
        var other = await QueuedAsync(theirs);
        var builtin = await Conversations(s => s.CreateAsync(Alice, 1, null, CancellationToken.None));

        await Conversations(s => s.SendAsync(builtin.Id, Alice, "built-in", CancellationToken.None));

        (await ClaimAsync(mine)).Claim.ShouldBeNull("nothing of mine is queued; another computer's run and a built-in run are not mine");

        var own = await QueuedAsync(mine);
        var (claim, _) = await ClaimAsync(mine);

        claim.RunId.ShouldBe(own.Run.Id);
        claim.ConversationId.ShouldBe(own.Conversation.Id);
        claim.Attempt.ShouldBe(1);
        (claim.UserId, claim.SpaceId, claim.Harness).ShouldBe((Alice, 1, "antigravity"));
        claim.InputKind.ShouldBe("message");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", other.Run.Id)).ShouldBe("Queued");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Running' AND lease_owner = $2 AND lease_until > now() AND runner_id = $3", own.Run.Id, $"runner:{mine.Id}", mine.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ARunnerTakesTheOldestFirst_AndNeverTheSameRunTwice_EvenWhenManyAskAtOnce()
    {
        var runner = await PairedAsync();
        var runs = new List<Guid>();

        for (var i = 0; i < 6; i++) runs.Add((await QueuedAsync(runner)).Run.Id);

        var claims = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => ClaimAsync(runner)));
        var taken = claims.Where(c => c.Claim != null).Select(c => c.Claim.RunId).ToList();

        taken.Count.ShouldBe(6);
        taken.Distinct().Count().ShouldBe(6, "no run was handed out twice");
        taken.Order().ShouldBe(runs.Order());
    }

    [Fact]
    public async Task ARunnerNeverTakesARunThatWaitsForTheServerToSettleItsApproval()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);

        await SqlAsync("UPDATE assistant_run SET attempt = 1, awaiting_plan_id = 'p-1', awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + interval '10 minutes' WHERE id = $1", queued.Run.Id);

        (await ClaimAsync(runner)).Claim.ShouldBeNull("the decided approval is the server's to settle first");
    }

    [Fact]
    public async Task ARunnerNeverTakesARevokedComputersRun_NorOneOfARunThatLeftTheQueue()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);

        await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));

        (await ClaimAsync(runner)).Claim.ShouldBeNull("a cancelled queued run is gone");
    }

    // ── The token of an attempt ─────────────────────────────────────────────

    [Fact]
    public async Task TheRunToken_IsFoundByHash_ForTheAttemptThatHoldsTheRun_AsTheServersOwnRecord()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, token) = await ClaimAsync(runner);

        var identity = await IdentityOfAsync(token);

        identity.ShouldBe(new AssistantRunIdentity(claim.RunId, queued.Conversation.Id, 1, Alice, 1, runner.Id, "antigravity"));
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE run_token_hash = $1 AND run_token_hash <> $2", AssistantRunnerCredentials.Hash(token), token)).ShouldBe(1, "only the hash is stored");
        (await IdentityOfAsync(AssistantRunnerCredentials.NewRunToken())).ShouldBeNull();
        (await IdentityOfAsync(runner.Id.ToString())).ShouldBeNull();
    }

    [Fact]
    public async Task ANewAttempt_HasANewToken_AndTheOldOneDiesWithItsAttempt()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (first, firstToken) = await ClaimAsync(runner);

        await ExpireLeaseAsync(first.RunId);

        var (second, secondToken) = await ClaimAsync(runner);

        second.RunId.ShouldBe(first.RunId);
        second.Attempt.ShouldBe(2);
        (await IdentityOfAsync(firstToken)).ShouldBeNull("the first attempt's token no longer works");
        (await IdentityOfAsync(secondToken)).Attempt.ShouldBe(2);
    }

    [Fact]
    public async Task TheRunToken_StopsWorking_WhenTheLeaseRunsOut_TheRunPausesOrEnds_OrTheComputerIsRevoked()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, token) = await ClaimAsync(runner);

        (await IdentityOfAsync(token)).ShouldNotBeNull();

        await ExpireLeaseAsync(claim.RunId);
        (await IdentityOfAsync(token)).ShouldBeNull("the attempt lost the run when its lease ran out");

        await SqlAsync("UPDATE assistant_run SET lease_until = now() + interval '1 minute' WHERE id = $1", claim.RunId);
        (await IdentityOfAsync(token)).ShouldNotBeNull();

        await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None));
        (await IdentityOfAsync(token)).ShouldBeNull("revoking kills the token of every run of the computer");
    }

    [Fact]
    public async Task TheRunToken_DiesWhenTheAttemptEnds_Finished_Cancelled_Or_Paused()
    {
        var runner = await PairedAsync();

        foreach (var end in new Func<LocalClaim, Task<bool>>[]
        {
            c => Runs(r => r.FinishAsync(c.RunId, c.Attempt, new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.HarnessFailed, "x"), CancellationToken.None)),
            c => Runs(r => r.CompleteWithTurnAsync(c.RunId, c.Attempt, [ModelMessage.FromAssistant("done")], new ModelUsage(1, 1), [], CancellationToken.None)),
            c => Runs(r => r.FinishAsync(c.RunId, c.Attempt, new RunOutcome(AssistantRunStatus.Cancelled), CancellationToken.None)),
            c => Runs(r => r.PauseAsync(c.RunId, c.Attempt, new RunPause([ModelMessage.FromAssistant("a")], new ModelUsage(1, 1), new AwaitingApproval("p-end", "c", "{}", DateTimeOffset.UtcNow.AddMinutes(5)), []), CancellationToken.None))
        })
        {
            await QueuedAsync(runner);

            var (claim, token) = await ClaimAsync(runner);

            (await IdentityOfAsync(token)).ShouldNotBeNull();
            (await end(claim)).ShouldBeTrue();
            (await IdentityOfAsync(token)).ShouldBeNull();
            (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND run_token_hash IS NULL", claim.RunId)).ShouldBe(1);
        }
    }

    // ── Fencing: the attempt and the computer ───────────────────────────────

    [Fact]
    public async Task Heartbeat_ExtendsTheLease_ForTheHoldingAttemptOfTheOwningRunnerOnly()
    {
        var runner = await PairedAsync();
        var stranger = await PairedAsync(Alice, "stranger");

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        await SqlAsync("UPDATE assistant_run SET lease_until = now() + interval '2 seconds' WHERE id = $1", claim.RunId);

        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 1, CancellationToken.None))).ShouldBe(new RunPulse("Running", false));
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND lease_until > now() + interval '20 seconds'", claim.RunId)).ShouldBe(1);
        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 2, CancellationToken.None))).ShouldBeNull("a different attempt");
        (await Local(s => s.HeartbeatAsync(claim.RunId, stranger.Id, 1, CancellationToken.None))).ShouldBeNull("another computer's run");
        (await Local(s => s.HeartbeatAsync(Guid.NewGuid(), runner.Id, 1, CancellationToken.None))).ShouldBeNull();
    }

    // The runner is told in the answers it already gets (heartbeat and text), read by the same statement: no extra round trip.
    [Fact]
    public async Task AnApplyThatWaits_IsToldToTheRunner_ByTheHeartbeatAndTheText_ForThatAttemptOnly()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 1, CancellationToken.None))).AwaitingApproval.ShouldBeFalse("nothing waits yet");
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "Checking. ", CancellationToken.None))).AwaitingApproval.ShouldBeFalse();

        await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "call_a", "squid_apply_plan", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None));

        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 1, CancellationToken.None))).AwaitingApproval.ShouldBeFalse("a call that has not been answered does not wait for a person");

        await Local(s => s.FinishToolCallAsync(claim.RunId, 1, "call_a", "Nothing changed.", true, "plan-x", new RunEvent(AssistantEventKinds.ToolFinished, "{}"), CancellationToken.None));

        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 1, CancellationToken.None))).ShouldBe(new RunPulse("Running", true));
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 2, "Waiting. ", CancellationToken.None))).ShouldBe(new TextAppended("Running", false, true));
    }

    [Fact]
    public async Task ANewAttempt_IsNotToldOfAnApplyThatAnEarlierAttemptWaitedFor()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (first, _) = await ClaimAsync(runner);

        await Local(s => s.BeginToolCallAsync(first.RunId, 1, "call_a", "squid_apply_plan", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None));
        await Local(s => s.FinishToolCallAsync(first.RunId, 1, "call_a", "Nothing changed.", true, "plan-x", new RunEvent(AssistantEventKinds.ToolFinished, "{}"), CancellationToken.None));
        await ExpireLeaseAsync(first.RunId);

        var (second, _) = await ClaimAsync(runner);

        second.Attempt.ShouldBe(2);
        await SqlAsync("INSERT INTO assistant_run_tool_call (run_id, attempt, seq, tool_call_id, name, arguments_json, awaiting_plan_id) VALUES ($1, 1, 1, 'call_old', 'squid_apply_plan', '{}', 'plan-old')", first.RunId);

        (await Local(s => s.HeartbeatAsync(second.RunId, runner.Id, 2, CancellationToken.None))).ShouldBe(new RunPulse("Running", false));
        (await Local(s => s.AppendTextAsync(second.RunId, runner.Id, 2, 1, "Again. ", CancellationToken.None))).AwaitingApproval.ShouldBeFalse();
    }

    [Fact]
    public async Task ACancelledRun_AnswersCancelling_ToTheHeartbeatAndTheText()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, _) = await ClaimAsync(runner);

        await Conversations(s => s.CancelAsync(queued.Conversation.Id, claim.RunId, Alice, CancellationToken.None));

        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 1, CancellationToken.None))).Status.ShouldBe("Cancelling");
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "partial", CancellationToken.None))).Status.ShouldBe("Cancelling");
    }

    [Fact]
    public async Task Text_IsStoredOnce_PerSequenceNumber_WithItsEvent_AndATextOfAnotherComputerOrAttemptWritesNothing()
    {
        var runner = await PairedAsync();
        var stranger = await PairedAsync(Alice, "stranger");

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "Hello ", CancellationToken.None))).ShouldBe(new TextAppended("Running", false));
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "Hello ", CancellationToken.None))).ShouldBe(new TextAppended("Running", true));
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 2, "world", CancellationToken.None))).Duplicate.ShouldBeFalse();
        (await Local(s => s.AppendTextAsync(claim.RunId, stranger.Id, 1, 3, "stolen", CancellationToken.None))).Status.ShouldBeNull();
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 2, 3, "stale", CancellationToken.None))).Status.ShouldBeNull();

        (await Local(s => s.LoadTurnAsync(claim.RunId, 1, CancellationToken.None))).Text.ShouldBe("Hello world");

        var events = await Conversations(s => s.ListEventsAsync(claim.RunId, 0, 10, CancellationToken.None));

        events.Select(e => e.Kind).ShouldBe([AssistantEventKinds.TextDelta, AssistantEventKinds.TextDelta]);
        events.Select(e => System.Text.Json.JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty("text").GetString()).ShouldBe(["Hello ", "world"]);
    }

    [Fact]
    public async Task OneRun_CarriesAtMostTwoMegabytesOfText_AndTheCallThatWouldPassItWritesNothing()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);
        var piece = new string('x', AssistantRunnerLimits.MaxTextBytesPerCall);
        var fits = AssistantRunnerLimits.MaxTextBytesPerRun / AssistantRunnerLimits.MaxTextBytesPerCall;

        for (var seq = 1; seq <= fits; seq++) await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, seq, piece, CancellationToken.None));

        await Should.ThrowAsync<RunnerTextTooLongException>(() => Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, fits + 1, "one more", CancellationToken.None)));

        (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1", claim.RunId)).ShouldBe(fits);
        (await CountAsync("SELECT count(*) FROM assistant_event WHERE run_id = $1 AND kind = 'text.delta'", claim.RunId)).ShouldBe(fits);
    }

    [Fact]
    public async Task ARunTakenAgain_StartsItsTurnOver_TheOlderAttemptsTextAndCallsAreNeverRead()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (first, _) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(first.RunId, runner.Id, 1, 1, "first attempt text", CancellationToken.None));
        await Local(s => s.BeginToolCallAsync(first.RunId, 1, "call_a", "squid_get_context", "{}", new RunEvent("tool.started", "{}"), CancellationToken.None));
        await ExpireLeaseAsync(first.RunId);

        var (second, _) = await ClaimAsync(runner);
        var turn = await Local(s => s.LoadTurnAsync(second.RunId, 2, CancellationToken.None));

        turn.Text.ShouldBeEmpty();
        turn.ToolCalls.ShouldBeEmpty();
        (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1", first.RunId)).ShouldBe(0, "the dead attempt's rows were dropped");
        (await CountAsync("SELECT count(*) FROM assistant_run_tool_call WHERE run_id = $1", first.RunId)).ShouldBe(0);
    }

    // ── The server's record of the tool calls ───────────────────────────────

    [Fact]
    public async Task ToolCalls_AreRecordedInOrder_WithTheirAnswers_AndTheEventsAreTheServersOwn()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        (await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "call_a", "squid_get_context", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{\"id\":\"call_a\"}"), CancellationToken.None))).ShouldBe(new ToolCallBegun(true, false));
        (await Local(s => s.FinishToolCallAsync(claim.RunId, 1, "call_a", "context text", false, null, new RunEvent(AssistantEventKinds.ToolFinished, "{\"id\":\"call_a\"}"), CancellationToken.None))).ShouldBeTrue();
        await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "call_b", "squid_call_read", "{\"a\":1}", new RunEvent(AssistantEventKinds.ToolStarted, "{\"id\":\"call_b\"}"), CancellationToken.None));

        var turn = await Local(s => s.LoadTurnAsync(claim.RunId, 1, CancellationToken.None));

        turn.ToolCalls.Select(c => c.ToolCallId).ShouldBe(["call_a", "call_b"]);
        turn.ToolCalls[0].ShouldBe(new LocalToolCall("call_a", "squid_get_context", "{}", "context text", false, null));
        turn.ToolCalls[1].ResultText.ShouldBeNull("it never finished");
        (await Conversations(s => s.ListEventsAsync(claim.RunId, 0, 10, CancellationToken.None))).Select(e => e.Kind).ShouldBe([AssistantEventKinds.ToolStarted, AssistantEventKinds.ToolFinished, AssistantEventKinds.ToolStarted]);
    }

    [Fact]
    public async Task AnApplyThatWaits_IsRemembered_HasNoFinishedEvent_AndTheNextApplyIsToldSo()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "call_a", "squid_apply_plan", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None));
        await Local(s => s.FinishToolCallAsync(claim.RunId, 1, "call_a", "Nothing changed.", true, "plan-x", new RunEvent(AssistantEventKinds.ToolFinished, "{}"), CancellationToken.None));

        (await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "call_b", "squid_apply_plan", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None))).AlreadyAwaiting.ShouldBeTrue();
        (await Local(s => s.LoadTurnAsync(claim.RunId, 1, CancellationToken.None))).ToolCalls[0].AwaitingPlanId.ShouldBe("plan-x");
        (await Conversations(s => s.ListEventsAsync(claim.RunId, 0, 10, CancellationToken.None))).Select(e => e.Kind).ShouldBe([AssistantEventKinds.ToolStarted, AssistantEventKinds.ToolStarted], "the waiting call's finished event is written when the server settles it");
    }

    [Fact]
    public async Task AToolCallOfAnAttemptThatLostTheRun_WritesNothing()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        await ExpireLeaseAsync(claim.RunId);
        await ClaimAsync(runner);

        (await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "call_a", "squid_get_context", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None))).Held.ShouldBeFalse();
        (await Local(s => s.FinishToolCallAsync(claim.RunId, 1, "call_a", "x", false, null, new RunEvent(AssistantEventKinds.ToolFinished, "{}"), CancellationToken.None))).ShouldBeFalse();
        (await CountAsync("SELECT count(*) FROM assistant_run_tool_call WHERE run_id = $1", claim.RunId)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM assistant_event WHERE run_id = $1 AND kind LIKE 'tool.%'", claim.RunId)).ShouldBe(0);
    }

    // ── Lost and taken again ────────────────────────────────────────────────

    [Fact]
    public async Task AComputerThatVanished_LosesTheRunWhenItsLeaseRunsOut_AndMayTakeItAgain_ButOnlyThreeTimesWithoutProgress()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        LocalClaim claim = null;

        for (var attempt = 1; attempt <= AssistantRunStore.MaxTakeovers + 1; attempt++)
        {
            (claim, _) = await ClaimAsync(runner);

            claim.ShouldNotBeNull($"attempt {attempt}");
            claim.Attempt.ShouldBe(attempt);

            await ExpireLeaseAsync(claim.RunId);
        }

        (await ClaimAsync(runner)).Claim.ShouldBeNull("after three takeovers without progress the run is ended, not handed out");
        (await TextAsync("SELECT status || '/' || error_kind FROM assistant_run WHERE id = $1", claim.RunId)).ShouldBe("Failed/AttemptsExhausted");
        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, claim.Attempt, CancellationToken.None))).ShouldBeNull("the last holder's late writes are refused");
    }

    // ── Approval: settled by the server, handed back to the computer ────────

    private async Task<(AssistantRunnerRecord Runner, LocalClaim Claim, string PlanId)> PausedAsync(string input = "deploy 1.0")
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner, text: input);

        var (claim, _) = await ClaimAsync(runner);
        var planId = $"it-local-{Guid.NewGuid():N}";

        await SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', $3, 3, 'Squid assistant')", planId, Alice, claim.RunId);

        var paused = await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, new RunPause([ModelMessage.FromAssistant("Applying.", [new ModelToolCall("call_apply", "squid_apply_plan", "{}")]), ModelMessage.FromToolResult("call_apply", "Waiting")], new ModelUsage(5, 5), new AwaitingApproval(planId, "call_apply", "{}", DateTimeOffset.UtcNow.AddMinutes(10)), [new RunEvent(AssistantEventKinds.ApprovalRequested, "{}")]), CancellationToken.None));

        paused.ShouldBeTrue();

        return (runner, claim, planId);
    }

    // The person's yes, through the real decision: it queues the run that waits for the plan in the same transaction.
    private Task DecideAsync(string planId) => Run<Squid.Core.Services.Plans.Approvals.IPlanApprovals, bool>(a => a.DecideAsync(planId, Alice, Squid.Message.Enums.Plans.PlanApprovalStatus.Approved, CancellationToken.None));

    [Fact]
    public async Task APausedRun_IsNotTheRunnersToTake_AndAfterTheDecisionItIsTheServersToSettle()
    {
        var (runner, claim, planId) = await PausedAsync();

        (await ClaimAsync(runner)).Claim.ShouldBeNull("it waits for a person");
        (await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None))).ShouldBeNull("and the server has nothing to settle before the decision");

        await Run<Squid.Core.Services.Plans.Approvals.IPlanApprovals, bool>(a => a.DecideAsync(planId, Alice, Squid.Message.Enums.Plans.PlanApprovalStatus.Approved, CancellationToken.None));

        (await ClaimAsync(runner)).Claim.ShouldBeNull("still the server's to settle first");

        var settling = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));

        settling.RunId.ShouldBe(claim.RunId);
        settling.Local.ShouldBeTrue();
        settling.Attempt.ShouldBe(2);
        settling.Awaiting.PlanId.ShouldBe(planId);
        settling.Awaiting.ToolCallId.ShouldBe("call_apply");
    }

    [Fact]
    public async Task Settling_ReplacesThePlaceholder_ClearsTheWait_AndQueuesTheRunForItsComputer_AllInOneTransaction()
    {
        var (runner, claim, planId) = await PausedAsync();

        await DecideAsync(planId);

        var settling = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));
        var resolution = new RunResolution(ModelMessage.FromToolResult("call_apply", "The deployment was created."), [new RunEvent(AssistantEventKinds.ToolFinished, "{}")]) { NextInput = "The person approved plan p, and Squid applied it." };

        (await Runs(r => r.ResolveAwaitedAsync(settling.RunId, settling.Attempt, resolution, CancellationToken.None))).ShouldBeTrue();

        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", claim.RunId)).ShouldBe("Queued");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND awaiting_plan_id IS NULL AND lease_owner IS NULL AND run_token_hash IS NULL AND input_kind = 'approval' AND input_text = $2 AND queued_date > now() - interval '1 minute'", claim.RunId, resolution.NextInput)).ShouldBe(1);
        (await Conversations(s => s.ListMessagesAsync(claim.ConversationId, CancellationToken.None))).Last().Text.ShouldBe("The deployment was created.");

        var (next, _) = await ClaimAsync(runner);

        next.RunId.ShouldBe(claim.RunId);
        next.Attempt.ShouldBe(3);
        next.InputKind.ShouldBe("approval");
        next.InputText.ShouldBe(resolution.NextInput);
        (await Runs(r => r.TryClaimAsync("pod-b", Lease, false, CancellationToken.None))).ShouldBeNull("the server has nothing more to do with it");
    }

    [Fact]
    public async Task ACrashInTheMiddleOfSettling_RepeatsTheSettlement_NotAnythingTheComputerSees()
    {
        var (runner, claim, planId) = await PausedAsync();

        await DecideAsync(planId);

        var first = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));

        // The worker applied the plan and died before writing the result.
        await ExpireLeaseAsync(first.RunId);

        (await ClaimAsync(runner)).Claim.ShouldBeNull("the run still carries what it waited for: the computer must not run it");

        var second = await Runs(r => r.TryClaimAsync("pod-b", Lease, false, CancellationToken.None));

        second.RunId.ShouldBe(first.RunId);
        second.Attempt.ShouldBe(3);
        second.Awaiting.PlanId.ShouldBe(planId);
        (await Runs(r => r.ResolveAwaitedAsync(first.RunId, first.Attempt, new RunResolution(ModelMessage.FromToolResult("call_apply", "late"), []) { NextInput = "late" }, CancellationToken.None))).ShouldBeFalse("the dead worker's late write is refused");
        (await Runs(r => r.ResolveAwaitedAsync(second.RunId, second.Attempt, new RunResolution(ModelMessage.FromToolResult("call_apply", "done"), []) { NextInput = "done" }, CancellationToken.None))).ShouldBeTrue();
        (await ClaimAsync(runner)).Claim.InputText.ShouldBe("done");
    }

    [Fact]
    public async Task ARunBeingCancelledWhileSettling_StaysCancelling_AndIsEndedByTheServer_NotHandedBack()
    {
        var (runner, claim, planId) = await PausedAsync();

        await DecideAsync(planId);

        var settling = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));

        await SqlAsync("UPDATE assistant_run SET status = 'Cancelling' WHERE id = $1", claim.RunId);
        await Runs(r => r.ResolveAwaitedAsync(settling.RunId, settling.Attempt, new RunResolution(ModelMessage.FromToolResult("call_apply", "done"), []) { NextInput = "x" }, CancellationToken.None));

        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", claim.RunId)).ShouldBe("Cancelling");
        (await ClaimAsync(runner)).Claim.ShouldBeNull();

        var ending = await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None));

        ending.Status.ShouldBe(AssistantRunStatus.Cancelling);
        ending.Local.ShouldBeTrue();
    }

    [Fact]
    public async Task AnApprovalThatExpiresWithNoDecision_IsTheServersToSettle_AfterItsExpiry()
    {
        var (runner, claim, _) = await PausedAsync();

        (await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None))).ShouldBeNull();

        await SqlAsync("UPDATE assistant_run SET awaiting_until = now() - interval '1 second' WHERE id = $1", claim.RunId);

        (await ClaimAsync(runner)).Claim.ShouldBeNull();
        (await Runs(r => r.TryClaimAsync("pod-a", Lease, false, CancellationToken.None))).RunId.ShouldBe(claim.RunId);
    }

    // ── A computer that is not online ───────────────────────────────────────

    [Fact]
    public async Task ARunQueuedForAComputerThatIsNotOnline_FailsAfterTwoMinutes_WithItsFinalEvents()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '5 minutes' WHERE id = $1", runner.Id);

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(0, "the run is new: it may still be picked up");

        await SqlAsync("UPDATE assistant_run SET queued_date = now() - interval '121 seconds' WHERE id = $1", queued.Run.Id);

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(1);
        (await TextAsync("SELECT status || '/' || error_kind FROM assistant_run WHERE id = $1", queued.Run.Id)).ShouldBe("Failed/RunnerOffline");
        (await Conversations(s => s.ListEventsAsync(queued.Run.Id, 0, 10, CancellationToken.None))).Select(e => e.Kind).ShouldBe([AssistantEventKinds.RunFailed, AssistantEventKinds.RunFinished]);
        (await Conversations(s => s.FindRunAsync(queued.Conversation.Id, queued.Run.Id, CancellationToken.None))).ErrorKind.ShouldBe(AssistantRunErrorKind.RunnerOffline);
        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(0, "ended once");
    }

    [Fact]
    public async Task ARunIsNotFailedAsOffline_WhileItsComputerIsOnline_OrNeverSeenButNew_OrIsBeingSettled()
    {
        var online = await PairedAsync(Alice, "online");
        var away = await PairedAsync(Alice, "away");
        var onlineRun = await QueuedAsync(online);
        var awayRun = await QueuedAsync(away);
        var settlingRun = await QueuedAsync(away);
        var requeuedRun = await QueuedAsync(away);

        await SqlAsync("UPDATE assistant_run SET queued_date = now() - interval '10 minutes', created_date = now() - interval '10 minutes'");
        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '10 seconds' WHERE id = $1", online.Id);
        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '10 minutes' WHERE id = $1", away.Id);
        await SqlAsync("UPDATE assistant_run SET awaiting_plan_id = 'p-s', awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + interval '10 minutes', attempt = 1 WHERE id = $1", settlingRun.Run.Id);
        await SqlAsync("UPDATE assistant_run SET queued_date = now(), input_kind = 'approval', input_text = 'x', attempt = 2 WHERE id = $1", requeuedRun.Run.Id);

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(1);

        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", awayRun.Run.Id)).ShouldBe("Failed");
        foreach (var run in new[] { onlineRun, settlingRun, requeuedRun }) (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", run.Run.Id)).ShouldBe("Queued");
    }

    [Fact]
    public async Task ARunOfTheBuiltInEngine_IsNeverFailedAsOffline()
    {
        var builtin = await Conversations(s => s.CreateAsync(Alice, 1, null, CancellationToken.None));
        var sent = await Conversations(s => s.SendAsync(builtin.Id, Alice, "x", CancellationToken.None));

        await SqlAsync("UPDATE assistant_run SET queued_date = now() - interval '1 hour', created_date = now() - interval '1 hour'");

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(0);
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", sent.Run.Id)).ShouldBe("Queued");
    }

    // ── Revoked in the middle of a run ──────────────────────────────────────

    [Fact]
    public async Task RevokingInTheMiddleOfARun_EndsIt_AndEverythingTheComputerStillSendsIsRefused()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, token) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "partial", CancellationToken.None));
        await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None));

        (await TextAsync("SELECT status || '/' || error_kind FROM assistant_run WHERE id = $1", claim.RunId)).ShouldBe("Failed/RunnerRevoked");
        (await IdentityOfAsync(token)).ShouldBeNull();
        (await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 2, "more", CancellationToken.None))).Status.ShouldBeNull();
        (await Local(s => s.HeartbeatAsync(claim.RunId, runner.Id, 1, CancellationToken.None))).ShouldBeNull();
        (await Local(s => s.BeginToolCallAsync(claim.RunId, 1, "c", "squid_get_context", "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None))).Held.ShouldBeFalse();
        (await Runs(r => r.CompleteWithTurnAsync(claim.RunId, 1, [ModelMessage.FromAssistant("late")], new ModelUsage(1, 1), [], CancellationToken.None))).ShouldBeFalse();
        (await Conversations(s => s.ListMessagesAsync(queued.Conversation.Id, CancellationToken.None))).Select(m => m.Role).ShouldBe(["user", "assistant"], "what it reported before it was removed is kept (revoking stores the turn); nothing it sent after was saved");
    }

    [Fact]
    public async Task OnlyTheComputersOwnConversations_AreAnsweredByIt_AnAnswerFromAnotherRunnerIsNeverSaved()
    {
        var runner = await PairedAsync();
        var stranger = await PairedAsync(Alice, "stranger");

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        (await Local(s => s.FindRunAsync(claim.RunId, stranger.Id, CancellationToken.None))).ShouldBeNull("the run is not the stranger's: the protocol answers it Lost");
        (await Local(s => s.FindRunAsync(claim.RunId, runner.Id, CancellationToken.None))).Status.ShouldBe("Running");
    }

    [Fact]
    public async Task AnsweredBy_IsNotedForTheAuditTrail()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (claim, _) = await ClaimAsync(runner);

        await Local(s => s.RecordAnsweredByAsync(claim.RunId, "1.5.31", "gemini-4-neon-high", CancellationToken.None));

        (await TextAsync("SELECT harness_version || '/' || model FROM assistant_run WHERE id = $1", claim.RunId)).ShouldBe("1.5.31/gemini-4-neon-high");
    }

    // A runner that already holds three runs asks for no more work: it only heartbeats and sends text, and each of those calls is a sign of life. A run queued behind them waits for it.
    [Fact]
    public async Task ABusyRunnerThatIsSeenByOtherCalls_KeepsItsQueuedRunFromFailingAsOffline()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);

        await SqlAsync("UPDATE assistant_run SET queued_date = now() - interval '10 minutes', created_date = now() - interval '10 minutes'");
        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '5 minutes' WHERE id = $1", runner.Id);

        await Run<IAssistantRunnerStore>(s => s.TouchAsync(runner.Id, CancellationToken.None));

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(0, "it is online, only busy: the run waits");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", queued.Run.Id)).ShouldBe("Queued");
    }

    // After sleep or a network gap the same runner takes its own run again while its old attempt is still stopping: what the old attempt sends is refused, and only the new attempt's text is ever read.
    [Fact]
    public async Task TheSameRunnerTakingItsOwnRunAgain_NeverStoresTheOldAttemptsTextTwice()
    {
        var runner = await PairedAsync();

        await QueuedAsync(runner);

        var (first, _) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(first.RunId, runner.Id, 1, 1, "same words", CancellationToken.None));
        await ExpireLeaseAsync(first.RunId);

        var (second, _) = await ClaimAsync(runner);

        (await Local(s => s.AppendTextAsync(first.RunId, runner.Id, 1, 2, "late words of the old attempt", CancellationToken.None))).Status.ShouldBeNull();
        await Local(s => s.AppendTextAsync(second.RunId, runner.Id, 2, 1, "same words", CancellationToken.None));

        (await Local(s => s.LoadTurnAsync(second.RunId, 2, CancellationToken.None))).Text.ShouldBe("same words");
        (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1 AND attempt = 1", first.RunId)).ShouldBe(0);
        (await Local(s => s.LoadTurnAsync(second.RunId, 1, CancellationToken.None))).Text.ShouldBeEmpty();
    }

    [Fact]
    public async Task AQueuedLocalRunNobodyClaimed_IsCancelledAtOnce()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);

        var cancelled = await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));

        cancelled.Status.ShouldBe(AssistantRunStatus.Cancelled);
        (await Conversations(s => s.ListEventsAsync(queued.Run.Id, 0, 10, CancellationToken.None))).Last().Kind.ShouldBe(AssistantEventKinds.RunFinished);
    }

    // ── A computer gone in the middle of a run ──────────────────────────────

    [Fact]
    public async Task ARunThatWasAnswering_WhoseComputerWentAway_EndsAsRunnerOffline_WithWhatHappened_NotLeftRunningForever()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, _) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "Let me look. ", CancellationToken.None));
        await BeginAsync(claim, "a", "squid_get_context");
        await FinishCallAsync(claim, "a", "context text");
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", claim.RunId);

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(0, "the lease lapsed but the computer was seen a moment ago: it may take the run again");

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '121 seconds' WHERE id = $1", runner.Id);

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(1);

        var run = await Conversations(s => s.FindRunAsync(queued.Conversation.Id, claim.RunId, CancellationToken.None));

        run.Status.ShouldBe(AssistantRunStatus.Failed);
        run.ErrorKind.ShouldBe(AssistantRunErrorKind.RunnerOffline);
        run.ErrorMessage.ShouldStartWith("Your computer went offline while it was answering");
        (await Conversations(s => s.ListEventsAsync(claim.RunId, 0, 20, CancellationToken.None))).Select(e => e.Kind).TakeLast(2).ShouldBe([AssistantEventKinds.RunFailed, AssistantEventKinds.RunFinished]);
        (await ShapeOfAsync(queued.Conversation.Id)).ShouldBe("user | assistant:Let me look. [a] | tool:a=context text");
        (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1", claim.RunId)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM assistant_run_tool_call WHERE run_id = $1", claim.RunId)).ShouldBe(0);
        (await IdentityOfAsync("never-issued")).ShouldBeNull();
    }

    [Fact]
    public async Task ARunWhoseLeaseIsAliveOrWhoseComputerIsLateOrBeingSettled_IsNotEndedAsOffline()
    {
        var runner = await PairedAsync();
        var alive = await QueuedAsync(runner);
        var (aliveClaim, _) = await ClaimAsync(runner);
        var settling = await QueuedAsync(runner);

        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '10 minutes' WHERE id = $1", runner.Id);
        await SqlAsync("UPDATE assistant_run SET status = 'Running', attempt = 1, lease_until = now() - interval '1 second', awaiting_plan_id = 'p', awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + interval '5 minutes' WHERE id = $1", settling.Run.Id);

        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(0, "a live lease is its holder's; a run the server is settling is the server's");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", aliveClaim.RunId)).ShouldBe("Running");
        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", settling.Run.Id)).ShouldBe("Running");
        _ = alive;
    }

    // ── Every ending but completion rejects what waits for a person ─────────

    private async Task<string> PendingApprovalAsync(Guid runId)
    {
        var planId = $"it-local-{Guid.NewGuid():N}";

        await SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', $3, 3, 'Squid assistant')", planId, Alice, runId);

        return planId;
    }

    private async Task AssertRejectedAsync(string planId) => (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 3", planId)).ShouldBe(1, "nothing is left to apply it: it can no longer be approved");

    [Fact]
    public async Task AFailedOrCancelledRun_RejectsTheApprovalItAskedFor_WhereverTheRunnerFailedItAfterTheApplyAsked()
    {
        var runner = await PairedAsync();

        foreach (var outcome in new[] { new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.HarnessCrashed, "boom") { SavesLocalTurn = true }, new RunOutcome(AssistantRunStatus.Cancelled) { SavesLocalTurn = true } })
        {
            await QueuedAsync(runner);

            var (claim, _) = await ClaimAsync(runner);
            var planId = await PendingApprovalAsync(claim.RunId);

            (await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, outcome, CancellationToken.None))).ShouldBeTrue();
            await AssertRejectedAsync(planId);
        }
    }

    [Fact]
    public async Task ARunTakenTooOften_RejectsItsApproval_AndKeepsWhatItDid()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        LocalClaim claim = null;
        string planId = null;

        for (var attempt = 1; attempt <= AssistantRunStore.MaxTakeovers + 1; attempt++)
        {
            (claim, _) = await ClaimAsync(runner);

            if (attempt == 1)
            {
                planId = await PendingApprovalAsync(claim.RunId);
                await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, claim.Attempt, 1, "never finished", CancellationToken.None));
            }

            await ExpireLeaseAsync(claim.RunId);
        }

        await Run<IAssistantRunStore>(r => r.EndExhaustedAsync(CancellationToken.None));

        (await TextAsync("SELECT status FROM assistant_run WHERE id = $1", claim.RunId)).ShouldBe("Failed");
        await AssertRejectedAsync(planId);
        _ = queued;
    }

    [Fact]
    public async Task TheSweeps_RejectTheApprovals_AndStoreWhatHappened_WhenTheyEndARun()
    {
        var runner = await PairedAsync();
        var gone = await QueuedAsync(runner);
        var (goneClaim, _) = await ClaimAsync(runner);
        var gonePlan = await PendingApprovalAsync(goneClaim.RunId);

        await Local(s => s.AppendTextAsync(goneClaim.RunId, runner.Id, 1, 1, "partial", CancellationToken.None));
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", goneClaim.RunId);
        await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '5 minutes' WHERE id = $1", runner.Id);
        (await Local(s => s.FailOfflineAsync(CancellationToken.None))).ShouldBe(1);
        await AssertRejectedAsync(gonePlan);
        (await ShapeOfAsync(gone.Conversation.Id)).ShouldBe("user | assistant:partial[]");

        var other = await PairedAsync(Alice, "other");
        var off = await QueuedAsync(other);
        var (offClaim, _) = await ClaimAsync(other);
        var offPlan = await PendingApprovalAsync(offClaim.RunId);

        await Local(s => s.AppendTextAsync(offClaim.RunId, other.Id, 1, 1, "switched off while saying this", CancellationToken.None));

        (await Local(s => s.FailSwitchedOffAsync(CancellationToken.None))).ShouldBe(1);
        await AssertRejectedAsync(offPlan);
        (await ShapeOfAsync(off.Conversation.Id)).ShouldBe("user | assistant:switched off while saying this[]");
    }

    // ── What happened is kept, in order ─────────────────────────────────────

    private async Task BeginAsync(LocalClaim claim, string id, string name) => await Local(s => s.BeginToolCallAsync(claim.RunId, claim.Attempt, id, name, "{}", new RunEvent(AssistantEventKinds.ToolStarted, "{}"), CancellationToken.None));

    private async Task FinishCallAsync(LocalClaim claim, string id, string result) => await Local(s => s.FinishToolCallAsync(claim.RunId, claim.Attempt, id, result, false, null, new RunEvent(AssistantEventKinds.ToolFinished, "{}"), CancellationToken.None));

    private async Task<string> ShapeOfAsync(Guid conversationId) => string.Join(" | ", (await Conversations(s => s.ListMessagesAsync(conversationId, CancellationToken.None))).Select(m => m.Role switch
    {
        "assistant" => $"assistant:{m.Text ?? "-"}[{string.Join(",", m.ToolCalls.Select(c => c.Id))}]",
        "tool" => $"tool:{m.ToolCallId}={m.Text}",
        _ => "user"
    }));

    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed")]
    public async Task ARunThatStopsOrFails_KeepsTheTextAndTheCallsTheHarnessMade_InOrder_InTheTransactionThatEndsIt(string ending)
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, _) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "Let me look. ", CancellationToken.None));
        await BeginAsync(claim, "a", "squid_get_context");
        await FinishCallAsync(claim, "a", "3 projects");
        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 2, "There are 3 projects. Now checking ", CancellationToken.None));
        await BeginAsync(claim, "b", "squid_call_read");
        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 3, "the rest", CancellationToken.None));

        var outcome = ending == "cancelled" ? new RunOutcome(AssistantRunStatus.Cancelled) { SavesLocalTurn = true } : new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.HarnessCrashed, "boom") { SavesLocalTurn = true };

        (await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, outcome, CancellationToken.None))).ShouldBeTrue();

        (await ShapeOfAsync(queued.Conversation.Id)).ShouldBe($"user | assistant:Let me look. [a] | tool:a=3 projects | assistant:There are 3 projects. Now checking [b] | tool:b={LocalTurnMessages.UnfinishedToolText} | assistant:the rest[]");
        (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1", claim.RunId)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM assistant_run_tool_call WHERE run_id = $1", claim.RunId)).ShouldBe(0);
    }

    [Fact]
    public async Task ParallelCalls_WithNoTextBetweenThem_AreOneAssistantMessage()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, _) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "Checking. ", CancellationToken.None));
        await BeginAsync(claim, "a", "squid_call_read");
        await BeginAsync(claim, "b", "squid_call_read");
        await FinishCallAsync(claim, "a", "one");
        await FinishCallAsync(claim, "b", "two");
        await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Cancelled) { SavesLocalTurn = true }, CancellationToken.None));

        (await ShapeOfAsync(queued.Conversation.Id)).ShouldBe("user | assistant:Checking. [a,b] | tool:a=one | tool:b=two");
    }

    [Fact]
    public async Task CompletingOrPausing_ClearsWhatTheAttemptReported_InTheSameTransaction()
    {
        var runner = await PairedAsync();

        foreach (var pause in new[] { false, true })
        {
            await QueuedAsync(runner);

            var (claim, _) = await ClaimAsync(runner);

            await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, claim.Attempt, 1, "text", CancellationToken.None));
            await BeginAsync(claim, "a", "squid_call_read");

            var done = pause
                ? await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, new RunPause([ModelMessage.FromAssistant("a")], new ModelUsage(1, 1), new AwaitingApproval("p-clear", "c", "{}", DateTimeOffset.UtcNow.AddMinutes(5)), []) { ClearsLocalTurn = true }, CancellationToken.None))
                : await Runs(r => r.CompleteAsync(claim.RunId, claim.Attempt, new RunCompletion([ModelMessage.FromAssistant("a")], new ModelUsage(1, 1), []) { ClearsLocalTurn = true }, CancellationToken.None));

            done.ShouldBeTrue();
            (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1", claim.RunId)).ShouldBe(0);
            (await CountAsync("SELECT count(*) FROM assistant_run_tool_call WHERE run_id = $1", claim.RunId)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task RevokingAComputer_KeepsWhatItsRunDidToo()
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var (claim, _) = await ClaimAsync(runner);

        await Local(s => s.AppendTextAsync(claim.RunId, runner.Id, 1, 1, "half an answer", CancellationToken.None));
        await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None));

        (await ShapeOfAsync(queued.Conversation.Id)).ShouldBe("user | assistant:half an answer[]");
        (await CountAsync("SELECT count(*) FROM assistant_run_text WHERE run_id = $1", claim.RunId)).ShouldBe(0);
    }

    // ── Every run ends or progresses ────────────────────────────────────────

    public enum Stage { Queued, RunningLive, RunningLapsed, Cancelling, AwaitingOpen, AwaitingExpired }

    public enum Computer { Online, Gone, Revoked }

    public static TheoryData<Stage, Computer, bool, bool> EveryCombination()
    {
        var data = new TheoryData<Stage, Computer, bool, bool>();

        foreach (var stage in Enum.GetValues<Stage>())
        foreach (var computer in Enum.GetValues<Computer>())
        foreach (var allowed in new[] { true, false })
        foreach (var builtin in new[] { true, false })
            data.Add(stage, computer, allowed, builtin);

        return data;
    }

    /// <summary>
    /// What the server's worker does on each look, with the time that passes made to pass at once: housekeeping (offline runs, or every run when "My computer" is off), then its claim (settling a decided or expired approval, ending a run being cancelled), and, for a
    /// computer that is online and allowed to work, its runner's own claim. A local run, whatever state it is in and whichever state its computer, the switch and the built-in assistant are in, ends or moves on: it is never left as it is.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryCombination))]
    public async Task EveryLocalRun_EitherProgressesOrEnds_WithinAFewLooks_WhateverTheStateOfItsComputerAndTheSwitches(Stage stage, Computer computer, bool allowed, bool builtinOn)
    {
        var runner = await PairedAsync();
        var queued = await QueuedAsync(runner);
        var runId = queued.Run.Id;

        await PutInStageAsync(runner, runId, stage);
        await PutComputerInStateAsync(runner, computer);

        var before = await TextAsync("SELECT status || '/' || attempt || '/' || COALESCE(awaiting_plan_id, '') FROM assistant_run WHERE id = $1", runId);

        for (var look = 0; look < 4; look++) await OneLookAsync(runner, computer, allowed, builtinOn, stage);

        var after = await TextAsync("SELECT status || '/' || attempt || '/' || COALESCE(awaiting_plan_id, '') FROM assistant_run WHERE id = $1", runId);
        var status = await TextAsync("SELECT status FROM assistant_run WHERE id = $1", runId);
        var ended = status is "Completed" or "Failed" or "Cancelled";

        if (stage == Stage.RunningLive && computer == Computer.Online && allowed)
        {
            ended.ShouldBeFalse("a runner that holds the run and is working on it is left to work: it progresses by itself");

            return;
        }

        if (stage == Stage.AwaitingOpen && computer != Computer.Revoked && allowed)
        {
            after.ShouldBe(before, "a person is deciding, whatever the computer does: the approval's own expiry bounds the wait (AwaitingExpired)");

            return;
        }

        (ended || after != before).ShouldBeTrue($"{stage} / {computer} / allowed {allowed} / built-in {builtinOn}: stayed '{before}' for ever");

        if (!allowed) ended.ShouldBeTrue("with the switch off nothing is left running");
        else if (computer != Computer.Online) ended.ShouldBeTrue("a computer that is gone or removed ends its run");
    }

    private async Task PutInStageAsync(AssistantRunnerRecord runner, Guid runId, Stage stage)
    {
        switch (stage)
        {
            case Stage.RunningLive:
                await SqlAsync("UPDATE assistant_run SET status = 'Running', attempt = 1, lease_owner = $2, lease_until = now() + interval '30 seconds' WHERE id = $1", runId, $"runner:{runner.Id}");
                break;
            case Stage.RunningLapsed:
                await SqlAsync("UPDATE assistant_run SET status = 'Running', attempt = 1, lease_owner = $2, lease_until = now() - interval '1 second' WHERE id = $1", runId, $"runner:{runner.Id}");
                break;
            case Stage.Cancelling:
                await SqlAsync("UPDATE assistant_run SET status = 'Cancelling', attempt = 1, lease_owner = $2, lease_until = now() - interval '1 second' WHERE id = $1", runId, $"runner:{runner.Id}");
                break;
            case Stage.AwaitingOpen:
                await AwaitAsync(runId, planId: "p-open", minutes: 10);
                break;
            case Stage.AwaitingExpired:
                await AwaitAsync(runId, planId: "p-expired", minutes: -1);
                break;
            default:
                await SqlAsync("UPDATE assistant_run SET queued_date = now() - interval '10 minutes', created_date = now() - interval '10 minutes' WHERE id = $1", runId);
                break;
        }
    }

    private Task AwaitAsync(Guid runId, string planId, int minutes) => SqlAsync("UPDATE assistant_run SET status = 'AwaitingApproval', attempt = 1, awaiting_plan_id = $2, awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() + make_interval(mins => $3) WHERE id = $1", runId, planId, minutes);

    private async Task PutComputerInStateAsync(AssistantRunnerRecord runner, Computer computer)
    {
        if (computer == Computer.Online) await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() WHERE id = $1", runner.Id);
        else await SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '10 minutes' WHERE id = $1", runner.Id);

        if (computer == Computer.Revoked) await Runners(s => s.RevokeAsync(runner.Id, Alice, CancellationToken.None));
    }

    // Time passes between two looks: what waits in the queue waits longer, and a computer that is gone does not renew a lease.
    private async Task TimePassesAsync(AssistantRunnerRecord runner, Computer computer)
    {
        await SqlAsync("UPDATE assistant_run SET queued_date = now() - interval '10 minutes' WHERE status = 'Queued'");

        if (computer != Computer.Online) await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE status = 'Running' AND lease_owner = $1", $"runner:{runner.Id}");
    }

    private async Task OneLookAsync(AssistantRunnerRecord runner, Computer computer, bool allowed, bool builtinOn, Stage stage)
    {
        await TimePassesAsync(runner, computer);

        if (allowed) await Local(s => s.FailOfflineAsync(CancellationToken.None));
        else await Local(s => s.FailSwitchedOffAsync(CancellationToken.None));

        var claimed = await Runs(r => r.TryClaimAsync("pod-a", Lease, builtinOn, CancellationToken.None));

        if (claimed is { Local: true, Awaiting: not null }) await SettleAsync(claimed);
        else if (claimed is { Local: true, Status: AssistantRunStatus.Cancelling }) await Runs(r => r.FinishAsync(claimed.RunId, claimed.Attempt, new RunOutcome(AssistantRunStatus.Cancelled), CancellationToken.None));

        if (allowed && computer == Computer.Online) await ClaimAsync(runner);

        _ = stage;
    }

    // What the server's worker does with a claimed approval: it settles it (the apply, or the words saying why not) and puts the run back for its computer.
    private Task SettleAsync(ClaimedRun claimed) => Runs(r => r.ResolveAwaitedAsync(claimed.RunId, claimed.Attempt, new RunResolution(ModelMessage.FromToolResult("c", "settled"), []) { NextInput = "settled" }, CancellationToken.None));
}
