using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema (the DbUp script and the raw SQL of the two stores): the claim is <c>FOR UPDATE SKIP LOCKED</c> so two claimers never get one run; a
/// lease that expires hands the run to the next claimer with attempt + 1; and every write a run makes is compare-and-set on its attempt, so the claimer that lost the run changes nothing.
/// The one-active-run index, the cancel flow and the ownership of conversations are the database's and the store's, not a model's.
/// </summary>
public class AssistantRunsIntegrationTests : IntegrationTestBase<AssistantRunsIntegrationTests>
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const int Alice = 101;
    private const int Bob = 202;

    public AssistantRunsIntegrationTests() : base("AssistantRuns", "squid_it_assistant_runs")
    {
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_conversation", [], CancellationToken.None)).GetAwaiter().GetResult();
    }

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    // A conversation of Alice's with one message and its queued run.
    private async Task<(AssistantConversationDto Conversation, AssistantRunDto Run)> QueuedAsync(int userId = Alice, string text = "hello", int spaceId = 1)
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, spaceId, null, CancellationToken.None));
        var sent = await Conversations(s => s.SendAsync(conversation.Id, userId, text, CancellationToken.None));

        return (conversation, sent.Run);
    }

    // ── Claim ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Claim_TakesTheOldestQueuedRun_AsRunning_WithAttemptOne_AndTheLeaseOfItsOwner()
    {
        var first = await QueuedAsync();
        await QueuedAsync();

        var claimed = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        claimed.RunId.ShouldBe(first.Run.Id);
        claimed.Attempt.ShouldBe(1);
        claimed.Status.ShouldBe(AssistantRunStatus.Running);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Running' AND lease_owner = 'pod-a' AND lease_until > now() AND started_date IS NOT NULL", first.Run.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task Claim_WithNothingToDo_AnswersNull_AndARunAlreadyHeldIsNotTakenAgain()
    {
        (await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None))).ShouldBeNull();

        await QueuedAsync();
        await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        (await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None))).ShouldBeNull("a run whose lease is alive belongs to its holder");
    }

    [Fact]
    public async Task ManyClaimersAtOnce_NeverGetTheSameRun_AndEveryRunIsClaimedOnce()
    {
        const int runs = 12;

        for (var i = 0; i < runs; i++) await QueuedAsync(Alice + i);

        var claims = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => Runs(r => r.TryClaimAsync($"pod-{i % 4}", Lease, CancellationToken.None)))));
        var got = claims.Where(c => c != null).ToList();

        got.Count.ShouldBe(runs);
        got.Select(c => c.RunId).Distinct().Count().ShouldBe(runs, "no run was handed to two claimers");
        got.ShouldAllBe(c => c.Attempt == 1);
    }

    [Fact]
    public async Task ExpiredLease_HandsTheRunToTheNextClaimer_WithTheNextAttempt()
    {
        var queued = await QueuedAsync();

        await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", queued.Run.Id);

        var takeover = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        takeover.RunId.ShouldBe(queued.Run.Id);
        takeover.Attempt.ShouldBe(2);
        takeover.Status.ShouldBe(AssistantRunStatus.Running);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND lease_owner = 'pod-b' AND attempt = 2", queued.Run.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ACancellingRun_WhoseWorkerDied_IsTakenOverStillCancelling_SoItsNewWorkerEndsItCancelled()
    {
        var queued = await QueuedAsync();

        await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));
        await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", queued.Run.Id);

        var takeover = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        takeover.Status.ShouldBe(AssistantRunStatus.Cancelling);
        takeover.Attempt.ShouldBe(2);
    }

    // A worker that dies on the run every time it takes it up must not be given the run forever: the model tokens it spends restart with each attempt.
    private async Task<ClaimedRun> CrashTakeoversAsync(Guid runId, int times)
    {
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        for (var i = 0; i < times; i++)
        {
            await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", runId);

            claim = await Runs(r => r.TryClaimAsync($"pod-{i}", Lease, CancellationToken.None));
        }

        return claim;
    }

    [Fact]
    public async Task ARunTakenOverAfterTooManyCrashes_IsEndedFailed_WithItsFinalEvents_AndItsLastHolderIsFenced()
    {
        var queued = await QueuedAsync();
        var last = await CrashTakeoversAsync(queued.Run.Id, AssistantRunStore.MaxTakeovers);
        last.ShouldNotBeNull();
        last.Attempt.ShouldBe(AssistantRunStore.MaxTakeovers + 1, "the takeovers up to the limit still ran");
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", queued.Run.Id);

        var next = await Runs(r => r.TryClaimAsync("pod-z", Lease, CancellationToken.None));

        next.ShouldBeNull("the run is ended, not handed to a worker again");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Failed' AND error_kind = 'AttemptsExhausted' AND finished_date IS NOT NULL AND attempt = $2", queued.Run.Id, last.Attempt)).ShouldBe(1, "the attempt is not advanced: the fence stays as it was");
        (await Run<AssistantDb, List<string>>(db => db.QueryAsync("SELECT kind FROM assistant_event WHERE run_id = $1 ORDER BY seq", [queued.Run.Id], r => r.GetString(0), CancellationToken.None))).ShouldBe([AssistantEventKinds.RunFailed, AssistantEventKinds.RunFinished]);
        (await Runs(r => r.AppendEventsAsync(queued.Run.Id, last.Attempt, [new RunEvent(AssistantEventKinds.TextDelta, "{}")], CancellationToken.None))).ShouldBeFalse("a late write of the last holder is refused");
        (await Runs(r => r.TryClaimAsync("pod-y", Lease, CancellationToken.None))).ShouldBeNull();
        (await Conversations(s => s.SendAsync(queued.Conversation.Id, Alice, "again", CancellationToken.None))).Run.ShouldNotBeNull("the conversation is free for a new message");
    }

    [Fact]
    public async Task ARunWithOneTakeoverFewerThanTheLimit_IsStillTakenOver()
    {
        var queued = await QueuedAsync();

        var claim = await CrashTakeoversAsync(queued.Run.Id, AssistantRunStore.MaxTakeovers);

        claim.RunId.ShouldBe(queued.Run.Id);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Running' AND takeovers = $2", queued.Run.Id, AssistantRunStore.MaxTakeovers)).ShouldBe(1);
    }

    [Fact]
    public async Task WakesFromAnApproval_AreNotCrashes_SoARunApprovedManyTimesIsNeverEnded()
    {
        var queued = await QueuedAsync();
        ClaimedRun claim = null;

        for (var i = 0; i < AssistantRunStore.MaxTakeovers + 3; i++)
        {
            claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));
            claim.ShouldNotBeNull();
            await SqlAsync("UPDATE assistant_run SET status = 'AwaitingApproval', awaiting_plan_id = 'p', awaiting_tool_call_id = 'c', awaiting_arguments_json = '{}', awaiting_until = now() - interval '1 second', lease_until = NULL WHERE id = $1", queued.Run.Id);
        }

        claim.Attempt.ShouldBe(AssistantRunStore.MaxTakeovers + 3);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND takeovers = 0", queued.Run.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ACancellingRunPastTheLimit_IsStillTakenOver_SoItsNewWorkerEndsItCancelled()
    {
        var queued = await QueuedAsync();
        await CrashTakeoversAsync(queued.Run.Id, AssistantRunStore.MaxTakeovers);
        await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", queued.Run.Id);

        var takeover = await Runs(r => r.TryClaimAsync("pod-z", Lease, CancellationToken.None));

        takeover.Status.ShouldBe(AssistantRunStatus.Cancelling);
    }

    [Fact]
    public async Task AFinishedRun_IsNeverClaimed_EvenWithAnExpiredLease()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        (await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None))).ShouldBeTrue();
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 hour' WHERE id = $1", queued.Run.Id);

        (await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None))).ShouldBeNull();
    }

    [Fact]
    public async Task ReleasingTheLease_LetsAnotherClaimerTakeTheRunAtOnce_WithTheNextAttempt()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        (await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None))).ShouldBeNull("before the release the lease is alive");
        (await Runs(r => r.ReleaseLeaseAsync(claim.RunId, claim.Attempt, CancellationToken.None))).ShouldBeTrue();

        var takeover = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        takeover.RunId.ShouldBe(queued.Run.Id);
        takeover.Attempt.ShouldBe(2);
        (await Runs(r => r.AppendEventsAsync(claim.RunId, claim.Attempt, [new RunEvent("text.delta", "{}")], CancellationToken.None))).ShouldBeFalse("the releasing worker wrote nothing after letting go");
    }

    [Fact]
    public async Task ReleasingALeaseThatIsNoLongerTheCallers_ChangesNothing()
    {
        var (stale, holder, _) = await TakenOverAsync();

        (await Runs(r => r.ReleaseLeaseAsync(stale.RunId, stale.Attempt, CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.TryClaimAsync("pod-c", Lease, CancellationToken.None))).ShouldBeNull("the current holder's lease is untouched");
        (await Runs(r => r.RenewLeaseAsync(holder.RunId, holder.Attempt, Lease, CancellationToken.None))).ShouldBe(AssistantRunStatus.Running);
    }

    [Fact]
    public async Task ReleasingTheLeaseOfAnEndedRun_ChangesNothing()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None));

        (await Runs(r => r.ReleaseLeaseAsync(claim.RunId, claim.Attempt, CancellationToken.None))).ShouldBeFalse();
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Completed'", queued.Run.Id)).ShouldBe(1);
    }

    // ── The fence ───────────────────────────────────────────────────────────

    private async Task<(ClaimedRun Stale, ClaimedRun Holder, AssistantConversationDto Conversation)> TakenOverAsync()
    {
        var queued = await QueuedAsync();
        var stale = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", queued.Run.Id);

        var holder = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        return (stale, holder, queued.Conversation);
    }

    [Fact]
    public async Task Fence_AWriteOfTheOldAttempt_ChangesNothing_Messages_Events_Usage_OrStatus()
    {
        var (stale, holder, conversation) = await TakenOverAsync();
        var messagesBefore = await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", conversation.Id);

        (await Runs(r => r.AppendTurnAsync(stale.RunId, stale.Attempt, [ModelMessage.FromAssistant("stale answer")], new ModelUsage(100, 100), CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.AppendEventsAsync(stale.RunId, stale.Attempt, [new RunEvent("text.delta", "{}")], CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.FinishAsync(stale.RunId, stale.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.RenewLeaseAsync(stale.RunId, stale.Attempt, Lease, CancellationToken.None))).ShouldBeNull();

        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", conversation.Id)).ShouldBe(messagesBefore);
        (await CountAsync("SELECT count(*) FROM assistant_event WHERE run_id = $1", stale.RunId)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Running' AND input_tokens = 0 AND output_tokens = 0 AND attempt = $2", stale.RunId, holder.Attempt)).ShouldBe(1);
    }

    [Fact]
    public async Task Fence_TheCurrentAttemptWritesAndRenews_WhileTheOldOneIsRefused()
    {
        var (stale, holder, conversation) = await TakenOverAsync();

        (await Runs(r => r.AppendTurnAsync(holder.RunId, holder.Attempt, [ModelMessage.FromAssistant("real answer")], new ModelUsage(7, 3), CancellationToken.None))).ShouldBeTrue();
        (await Runs(r => r.AppendTurnAsync(stale.RunId, stale.Attempt, [ModelMessage.FromAssistant("stale answer")], new ModelUsage(1, 1), CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.RenewLeaseAsync(holder.RunId, holder.Attempt, Lease, CancellationToken.None))).ShouldBe(AssistantRunStatus.Running);

        var messages = await Runs(r => r.LoadMessagesAsync(conversation.Id, CancellationToken.None));

        messages.Select(m => m.Text).ShouldBe(["hello", "real answer"], "no duplicate or stale message");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND input_tokens = 7 AND output_tokens = 3", holder.RunId)).ShouldBe(1);
    }

    [Fact]
    public async Task Fence_AnEndedRun_RefusesEveryWrite_EvenOfItsOwnAttempt()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None));

        (await Runs(r => r.AppendEventsAsync(claim.RunId, claim.Attempt, [new RunEvent("text.delta", "{}")], CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [ModelMessage.FromAssistant("late")], new ModelUsage(1, 1), CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.Internal, "late"), CancellationToken.None))).ShouldBeFalse();
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Completed'", queued.Run.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ATurnsMessages_AreSavedAllOrNothing_InOrder_WithContiguousSequenceNumbers()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));
        var call = new ModelToolCall("c1", "squid_list_projects", "{}");

        await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [ModelMessage.FromAssistant("looking", [call]), ModelMessage.FromToolResult("c1", "alpha")], new ModelUsage(1, 1), CancellationToken.None));

        var saved = await Conversations(s => s.ListMessagesAsync(queued.Conversation.Id, CancellationToken.None));

        saved.Select(m => m.Seq).ShouldBe([1, 2, 3]);
        saved.Select(m => m.Role).ShouldBe(["user", "assistant", "tool"]);
        saved[1].ToolCalls.Single().Name.ShouldBe("squid_list_projects");
        saved[2].ToolCallId.ShouldBe("c1");
    }

    [Fact]
    public async Task EventsFromTheSameAttempt_AtOnce_GetDistinctContiguousSequenceNumbers()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Runs(r => r.AppendEventsAsync(claim.RunId, claim.Attempt, [new RunEvent("text.delta", $"{{\"i\":{i}}}")], CancellationToken.None)))));

        var events = await Conversations(s => s.ListEventsAsync(queued.Run.Id, 0, 100, CancellationToken.None));

        events.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, 20).Select(i => (long)i));
    }

    [Fact]
    public async Task Finish_WritesTheEndOfTheRun_AndItsFinalEvents_InOneTransaction_WithTheTokenTotals()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [ModelMessage.FromAssistant("a")], new ModelUsage(11, 4), CancellationToken.None));
        await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.ModelRateLimited, "Try again in a moment."), CancellationToken.None));

        var run = await Conversations(s => s.FindRunAsync(queued.Conversation.Id, queued.Run.Id, CancellationToken.None));
        var events = await Conversations(s => s.ListEventsAsync(queued.Run.Id, 0, 10, CancellationToken.None));

        (run.Status, run.ErrorKind, run.ErrorMessage, run.InputTokens, run.OutputTokens).ShouldBe((AssistantRunStatus.Failed, AssistantRunErrorKind.ModelRateLimited, "Try again in a moment.", 11L, 4L));
        run.FinishedDate.ShouldNotBeNull();
        events.Select(e => e.Kind).ShouldBe([AssistantEventKinds.RunFailed, AssistantEventKinds.RunFinished]);
        events[1].PayloadJson.ShouldContain("\"inputTokens\":11");
    }

    // ── One active run, cancel, ownership ───────────────────────────────────

    [Fact]
    public async Task AnActiveRun_RefusesASecondSend_AndTheDatabaseIndexIsWhatSaysSo()
    {
        var queued = await QueuedAsync();

        await Should.ThrowAsync<AssistantRunActiveException>(() => Conversations(s => s.SendAsync(queued.Conversation.Id, Alice, "again", CancellationToken.None)));
        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", queued.Conversation.Id)).ShouldBe(1, "the refused send left no message behind");

        var raw = await Should.ThrowAsync<Npgsql.PostgresException>(() => SqlAsync("INSERT INTO assistant_run (id, conversation_id, status) VALUES (gen_random_uuid(), $1, 'Running')", queued.Conversation.Id));

        raw.SqlState.ShouldBe("23505");
    }

    [Fact]
    public async Task TwoSendsAtOnce_ExactlyOneWins()
    {
        var conversation = await Conversations(s => s.CreateAsync(Alice, 1, null, CancellationToken.None));

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            try { await Conversations(s => s.SendAsync(conversation.Id, Alice, $"m{i}", CancellationToken.None)); return true; }
            catch (AssistantRunActiveException) { return false; }
        })));

        results.Count(won => won).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", conversation.Id)).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE conversation_id = $1", conversation.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task AfterTheRunEnds_AnotherMessageMayBeSent()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None));

        var second = await Conversations(s => s.SendAsync(queued.Conversation.Id, Alice, "next", CancellationToken.None));

        second.Message.Seq.ShouldBe(2);
        second.Run.Status.ShouldBe(AssistantRunStatus.Queued);
    }

    [Fact]
    public async Task TheLastRun_OfAConversationWhoseLatestRunWasCancelled_IsThatRun_WithNoActiveRun()
    {
        var queued = await QueuedAsync();

        await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));

        var last = await Conversations(s => s.FindLastRunAsync(queued.Conversation.Id, CancellationToken.None));

        last.Id.ShouldBe(queued.Run.Id);
        last.Status.ShouldBe(AssistantRunStatus.Cancelled);
        last.FinishedDate.ShouldNotBeNull();
        (await Conversations(s => s.FindActiveRunAsync(queued.Conversation.Id, CancellationToken.None))).ShouldBeNull();
    }

    [Fact]
    public async Task TheLastRun_IsTheNewestByCreatedDate_ASendAfterAFailedRun_MakesItBothTheLastAndTheActiveRun()
    {
        var first = await QueuedAsync();

        await SqlAsync("UPDATE assistant_run SET status = 'Failed', error_kind = 'ModelUnauthorized', finished_date = now(), created_date = now() - interval '1 minute' WHERE id = $1", first.Run.Id);

        var failed = await Conversations(s => s.FindLastRunAsync(first.Conversation.Id, CancellationToken.None));

        failed.Status.ShouldBe(AssistantRunStatus.Failed);
        failed.ErrorKind.ShouldBe(AssistantRunErrorKind.ModelUnauthorized);

        var sent = await Conversations(s => s.SendAsync(first.Conversation.Id, Alice, "again", CancellationToken.None));
        var last = await Conversations(s => s.FindLastRunAsync(first.Conversation.Id, CancellationToken.None));
        var active = await Conversations(s => s.FindActiveRunAsync(first.Conversation.Id, CancellationToken.None));

        last.Id.ShouldBe(sent.Run.Id);
        last.Status.ShouldBe(AssistantRunStatus.Queued);
        active.Id.ShouldBe(sent.Run.Id);
    }

    [Fact]
    public async Task TheLastRun_OfAConversationWithNoRun_IsNull_AndIsOfThatConversationOnly()
    {
        var empty = await Conversations(s => s.CreateAsync(Alice, 1, null, CancellationToken.None));

        await QueuedAsync();

        (await Conversations(s => s.FindLastRunAsync(empty.Id, CancellationToken.None))).ShouldBeNull();
    }

    [Fact]
    public async Task TheLastRunQuery_IsServedByAnIndexOnConversationAndCreatedDate()
    {
        (await CountAsync("SELECT count(*) FROM pg_indexes WHERE tablename = 'assistant_run' AND indexname = 'ix_assistant_run_conversation_created'")).ShouldBe(1);
    }

    [Fact]
    public async Task CancellingAQueuedRun_EndsItAtOnce_WithTheFinalEventAStreamWaitsFor()
    {
        var queued = await QueuedAsync();

        var run = await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));
        var events = await Conversations(s => s.ListEventsAsync(queued.Run.Id, 0, 10, CancellationToken.None));

        run.Status.ShouldBe(AssistantRunStatus.Cancelled);
        run.FinishedDate.ShouldNotBeNull();
        events.Select(e => e.Kind).ShouldBe([AssistantEventKinds.RunFinished]);
        (await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None))).ShouldBeNull("a cancelled run is not claimed");
    }

    [Fact]
    public async Task CancellingARunningRun_MarksItCancelling_TheHeartbeatSeesIt_AndItsWorkerEndsItCancelled()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        var marked = await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));

        marked.Status.ShouldBe(AssistantRunStatus.Cancelling);
        (await Runs(r => r.RenewLeaseAsync(claim.RunId, claim.Attempt, Lease, CancellationToken.None))).ShouldBe(AssistantRunStatus.Cancelling);

        (await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Cancelled), CancellationToken.None))).ShouldBeTrue();

        (await Conversations(s => s.FindRunAsync(queued.Conversation.Id, queued.Run.Id, CancellationToken.None))).Status.ShouldBe(AssistantRunStatus.Cancelled);
        (await Conversations(s => s.FindActiveRunAsync(queued.Conversation.Id, CancellationToken.None))).ShouldBeNull();
    }

    [Fact]
    public async Task CancellingARunThatAlreadyEnded_ChangesNothing_AndAnswersItAsItIs()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None));

        var run = await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Alice, CancellationToken.None));

        run.Status.ShouldBe(AssistantRunStatus.Completed);
    }

    [Fact]
    public async Task AForeignConversation_IsNotFound_ToRead_ToSendTo_ToCancelIn_AndNeverListed()
    {
        var queued = await QueuedAsync(Alice);

        (await Conversations(s => s.FindAsync(queued.Conversation.Id, Bob, CancellationToken.None))).ShouldBeNull();
        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Conversations(s => s.SendAsync(queued.Conversation.Id, Bob, "hi", CancellationToken.None)));
        (await Conversations(s => s.CancelAsync(queued.Conversation.Id, queued.Run.Id, Bob, CancellationToken.None))).ShouldBeNull();
        (await Conversations(s => s.ListAsync(Bob, 1, 0, 10, CancellationToken.None))).TotalCount.ShouldBe(0);
        (await Conversations(s => s.ListAsync(Alice, 1, 0, 10, CancellationToken.None))).TotalCount.ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Queued'", queued.Run.Id)).ShouldBe(1, "Bob's cancel did nothing");
    }

    [Fact]
    public async Task Conversations_ListNewestFirst_InPages_AndTheFirstMessageTitlesAnUntitledOne()
    {
        for (var i = 0; i < 3; i++) await QueuedAsync(Alice, $"question number {i}");

        var page = await Conversations(s => s.ListAsync(Alice, 1, 0, 2, CancellationToken.None));

        page.TotalCount.ShouldBe(3);
        page.Items.Count.ShouldBe(2);
        page.Items[0].Title.ShouldBe("question number 2");
        (await Conversations(s => s.ListAsync(Alice, 1, 2, 2, CancellationToken.None))).Items.Single().Title.ShouldBe("question number 0");
    }

    [Fact]
    public async Task ListingASpace_PagesAndCountsOnlyThatSpacesConversations_OfTheCaller_AndNeverAnotherUsers()
    {
        for (var i = 0; i < 3; i++) await QueuedAsync(Alice, $"space one {i}", 1);
        for (var i = 0; i < 2; i++) await QueuedAsync(Alice, $"space two {i}", 2);

        await QueuedAsync(Bob, "bob space one", 1);
        await QueuedAsync(Bob, "bob space two", 2);

        var firstPage = await Conversations(s => s.ListAsync(Alice, 1, 0, 2, CancellationToken.None));
        var secondPage = await Conversations(s => s.ListAsync(Alice, 1, 2, 2, CancellationToken.None));
        var other = await Conversations(s => s.ListAsync(Alice, 2, 0, 10, CancellationToken.None));

        firstPage.TotalCount.ShouldBe(3, "the count is of space 1 only, not Alice's five or the eight in all");
        firstPage.Items.Count.ShouldBe(2);
        secondPage.Items.Select(c => c.Title).ShouldBe(["space one 0"]);
        other.TotalCount.ShouldBe(2);
        other.Items.ShouldAllBe(c => c.SpaceId == 2);
        (await Conversations(s => s.ListAsync(Alice, 3, 0, 10, CancellationToken.None))).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task EventsAreReadAfterACursor_InOrder()
    {
        var queued = await QueuedAsync();
        var claim = await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None));

        await Runs(r => r.AppendEventsAsync(claim.RunId, claim.Attempt, [new RunEvent("a", "{}"), new RunEvent("b", "{}"), new RunEvent("c", "{}")], CancellationToken.None));

        (await Conversations(s => s.ListEventsAsync(queued.Run.Id, 1, 10, CancellationToken.None))).Select(e => e.Kind).ShouldBe(["b", "c"]);
        (await Conversations(s => s.ListEventsAsync(queued.Run.Id, 3, 10, CancellationToken.None))).ShouldBeEmpty();
    }
}
