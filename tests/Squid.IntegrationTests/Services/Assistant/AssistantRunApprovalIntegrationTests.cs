using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Enums.Assistant;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema: a run that waits for a person's approval. The pause is one fenced transaction (a stale attempt writes nothing); a decision wakes exactly the run that waits for that plan,
/// in the decision's own transaction; an expired approval makes the run claimable; cancelling a waiting run rejects its pending approval atomically; a waiting run counts as the conversation's active run; and a
/// settled wait replaces the placeholder in place.
/// </summary>
public class AssistantRunApprovalIntegrationTests : IntegrationTestBase<AssistantRunApprovalIntegrationTests>
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const int Alice = 301;
    private const string ArgumentsJson = "{\"token\":\"t\",\"spaceId\":1}";

    public AssistantRunApprovalIntegrationTests() : base("AssistantRunApproval", "squid_it_assistant_approval")
    {
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_conversation", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM plan_approval WHERE run_id IS NOT NULL OR plan_id LIKE 'it-asst-%'", [], CancellationToken.None)).GetAwaiter().GetResult();
    }

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private Task<bool> DecideAsync(string planId, PlanApprovalStatus decision, int userId = Alice) => Run<IPlanApprovals, bool>(a => a.DecideAsync(planId, userId, decision, CancellationToken.None));

    private async Task<string> StatusOfRunAsync(Guid runId) => (await Run<AssistantDb, List<string>>(db => db.QueryAsync("SELECT status FROM assistant_run WHERE id = $1", [runId], r => r.GetString(0), CancellationToken.None))).Single();

    // A conversation of Alice's whose run was claimed (attempt 1, Running).
    private async Task<(Guid ConversationId, ClaimedRun Claim)> RunningAsync(int userId = Alice)
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, 1, null, CancellationToken.None));

        await Conversations(s => s.SendAsync(conversation.Id, userId, "deploy 1.0 to Dev", CancellationToken.None));

        return (conversation.Id, await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None)));
    }

    // The pending approval the refused apply left, asked for by the run; expires in `minutes`.
    private Task ApprovalAsync(string planId, Guid? runId, int minutes = 10, int userId = Alice) => SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + make_interval(mins => $3), $4, 3, 'Squid assistant')", planId, userId, minutes, runId);

    private static RunPause PauseOf(string planId, int minutes = 10) => new([ModelMessage.FromAssistant("Applying.", [new ModelToolCall("c2", "squid_apply_plan", ArgumentsJson)]), ModelMessage.FromToolResult("c2", "Waiting for the person to approve")], new ModelUsage(7, 3), new AwaitingApproval(planId, "c2", ArgumentsJson, DateTimeOffset.UtcNow.AddMinutes(minutes)), [new RunEvent(AssistantEventKinds.TurnCompleted, "{}"), new RunEvent(AssistantEventKinds.ApprovalRequested, "{}")]);

    private async Task<(Guid ConversationId, ClaimedRun Claim, string PlanId)> AwaitingAsync(int minutes = 10)
    {
        var (conversationId, claim) = await RunningAsync();
        var planId = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(planId, claim.RunId, minutes);

        (await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, PauseOf(planId, minutes), CancellationToken.None))).ShouldBeTrue();

        return (conversationId, claim, planId);
    }

    // ── Pause ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Pause_WritesTheTurn_TheAwaitingState_TheEvents_AndReleasesTheLease_InOneTransaction()
    {
        var (conversationId, claim, planId) = await AwaitingAsync();

        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'AwaitingApproval' AND lease_owner IS NULL AND lease_until IS NULL AND awaiting_plan_id = $2 AND awaiting_tool_call_id = 'c2' AND awaiting_arguments_json = $3 AND awaiting_until > now() AND input_tokens = 7 AND output_tokens = 3", claim.RunId, planId, ArgumentsJson)).ShouldBe(1);

        var messages = await Conversations(s => s.ListMessagesAsync(conversationId, CancellationToken.None));
        var events = await Conversations(s => s.ListEventsAsync(claim.RunId, 0, 10, CancellationToken.None));

        messages.Select(m => m.Role).ShouldBe(["user", "assistant", "tool"]);
        events.Select(e => e.Kind).ShouldBe([AssistantEventKinds.TurnCompleted, AssistantEventKinds.ApprovalRequested]);
        (await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None))).ShouldBeNull("a waiting run is not claimed while its approval is open");
    }

    [Fact]
    public async Task Pause_IsFenced_AStaleAttemptWritesNothing_AndTheRunKeepsRunning()
    {
        var (conversationId, claim) = await RunningAsync();

        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", claim.RunId);

        var holder = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        (await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, PauseOf("it-asst-stale"), CancellationToken.None))).ShouldBeFalse();

        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", conversationId)).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_event WHERE run_id = $1", claim.RunId)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Running' AND awaiting_plan_id IS NULL AND input_tokens = 0 AND attempt = $2", claim.RunId, holder.Attempt)).ShouldBe(1);
    }

    [Fact]
    public async Task Pause_OfARunBeingCancelled_WritesNothing()
    {
        var (conversationId, claim) = await RunningAsync();

        await Conversations(s => s.CancelAsync(conversationId, claim.RunId, Alice, CancellationToken.None));

        (await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, PauseOf("it-asst-cancelling"), CancellationToken.None))).ShouldBeFalse();
        (await StatusOfRunAsync(claim.RunId)).ShouldBe("Cancelling");
        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", conversationId)).ShouldBe(1);
    }

    [Fact]
    public async Task Pause_AfterTheApprovalWasAlreadyDecided_QueuesTheRunAtOnce_SoNoDecisionIsLost()
    {
        var (_, claim) = await RunningAsync();
        var planId = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(planId, claim.RunId);

        (await DecideAsync(planId, PlanApprovalStatus.Approved)).ShouldBeTrue("the person was quicker than the pause: the run is still Running, so nothing could be woken");
        (await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, PauseOf(planId), CancellationToken.None))).ShouldBeTrue();

        (await StatusOfRunAsync(claim.RunId)).ShouldBe("Queued");
    }

    // The interleaving that lost the wake: the decision has updated the approval and tried to wake the run (still Running, so nothing), and commits only after the pause has read the approval.
    // The pause must wait for the decision on the approval row, so that its own check, or the decision's wake, sees the other.
    [Fact]
    public async Task ADecisionInFlightAcrossAPause_NeverLeavesTheRunAwaitingAnApprovalAlreadyDecided()
    {
        var (_, claim) = await RunningAsync();
        var planId = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(planId, claim.RunId);

        await using var connection = await Run<AssistantDb, Npgsql.NpgsqlConnection>(db => db.OpenAsync(CancellationToken.None));
        await using var decision = await connection.BeginTransactionAsync();

        (await AssistantDb.ExecuteAsync(connection, decision, Squid.Core.Services.Plans.Approvals.PostgresPlanApprovals.DecideSql, planId, Alice, (short)PlanApprovalStatus.Approved, (short)PlanApprovalStatus.Pending)).ShouldBe(1);
        (await AssistantDb.ExecuteAsync(connection, decision, Squid.Core.Services.Plans.Approvals.PostgresPlanApprovals.WakeRunSql, claim.RunId, planId)).ShouldBe(0, "the run is not yet waiting, so the decision's own wake finds nothing");

        var pausing = Task.Run(() => Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, PauseOf(planId), CancellationToken.None)));

        await Task.WhenAny(pausing, Task.Delay(TimeSpan.FromSeconds(1)));
        await decision.CommitAsync();

        (await pausing).ShouldBeTrue();
        (await StatusOfRunAsync(claim.RunId)).ShouldBe("Queued", "the decision was made while the pause was in flight: the run must not wait for it");
    }

    // ── Wake ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(PlanApprovalStatus.Approved)]
    [InlineData(PlanApprovalStatus.Rejected)]
    public async Task ADecision_WakesExactlyTheRunThatWaitsForThatPlan_AndItIsClaimedWithWhatItWaitedFor(PlanApprovalStatus decision)
    {
        var (_, waiting, planId) = await AwaitingAsync();
        var (_, bystander, otherPlan) = await AwaitingAsync();

        (await DecideAsync(planId, decision)).ShouldBeTrue();

        (await StatusOfRunAsync(waiting.RunId)).ShouldBe("Queued");
        (await StatusOfRunAsync(bystander.RunId)).ShouldBe("AwaitingApproval", "another run's wait is not touched");
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = $2", otherPlan, (short)PlanApprovalStatus.Pending)).ShouldBe(1);

        var claimed = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        claimed.RunId.ShouldBe(waiting.RunId);
        claimed.Attempt.ShouldBe(2);
        claimed.Status.ShouldBe(AssistantRunStatus.Running);
        claimed.Awaiting.ShouldNotBeNull();
        (claimed.Awaiting.PlanId, claimed.Awaiting.ToolCallId, claimed.Awaiting.ArgumentsJson).ShouldBe((planId, "c2", ArgumentsJson));
    }

    [Fact]
    public async Task ADecisionOnARowWithNoRun_TouchesNoRun()
    {
        var (_, waiting, _) = await AwaitingAsync();
        var plain = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(plain, null);

        (await DecideAsync(plain, PlanApprovalStatus.Approved)).ShouldBeTrue();

        (await StatusOfRunAsync(waiting.RunId)).ShouldBe("AwaitingApproval");
    }

    [Fact]
    public async Task ADecisionOnAnotherPlanOfTheSameRun_DoesNotWakeTheRunThatWaitsForThisOne()
    {
        var (_, waiting, _) = await AwaitingAsync();
        var otherPlan = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(otherPlan, waiting.RunId);

        (await DecideAsync(otherPlan, PlanApprovalStatus.Approved)).ShouldBeTrue();

        (await StatusOfRunAsync(waiting.RunId)).ShouldBe("AwaitingApproval");
    }

    [Fact]
    public async Task ADecisionThatIsRefused_WakesNothing_AndASecondDecisionIsRefused()
    {
        var (_, waiting, planId) = await AwaitingAsync();

        (await DecideAsync(planId, PlanApprovalStatus.Approved, userId: Alice + 1)).ShouldBeFalse("not their plan");
        (await StatusOfRunAsync(waiting.RunId)).ShouldBe("AwaitingApproval");
        (await DecideAsync(planId, PlanApprovalStatus.Rejected)).ShouldBeTrue();
        (await DecideAsync(planId, PlanApprovalStatus.Approved)).ShouldBeFalse("a decision is made once");
    }

    // ── Expiry ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnExpiredWait_IsClaimable_AnOpenOneIsNot()
    {
        var (_, open, _) = await AwaitingAsync(minutes: 10);
        var (_, expired, _) = await AwaitingAsync(minutes: 10);

        await SqlAsync("UPDATE assistant_run SET awaiting_until = now() - interval '1 second' WHERE id = $1", expired.RunId);

        var claimed = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        claimed.RunId.ShouldBe(expired.RunId);
        claimed.Attempt.ShouldBe(2);
        claimed.Awaiting.ShouldNotBeNull();
        (await Runs(r => r.TryClaimAsync("pod-c", Lease, CancellationToken.None))).ShouldBeNull();
        (await StatusOfRunAsync(open.RunId)).ShouldBe("AwaitingApproval");
    }

    // ── Cancel ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task CancellingAWaitingRun_EndsItCancelled_RejectsItsApprovalBySystem_AndNobodyCanApproveItAfterwards()
    {
        var (conversationId, claim, planId) = await AwaitingAsync();

        var run = await Conversations(s => s.CancelAsync(conversationId, claim.RunId, Alice, CancellationToken.None));

        run.Status.ShouldBe(AssistantRunStatus.Cancelled);
        run.FinishedDate.ShouldNotBeNull();
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 3 AND decided_by IS NULL AND decided_at IS NOT NULL", planId)).ShouldBe(1);

        var events = await Conversations(s => s.ListEventsAsync(claim.RunId, 0, 10, CancellationToken.None));

        events.Select(e => e.Kind).ShouldBe([AssistantEventKinds.TurnCompleted, AssistantEventKinds.ApprovalRequested, AssistantEventKinds.RunFinished]);
        events.Select(e => e.Seq).ShouldBe([1L, 2L, 3L]);
        events[2].PayloadJson.ShouldContain("\"status\":\"Cancelled\"");
        events[2].PayloadJson.ShouldContain("\"inputTokens\":7");
        (await DecideAsync(planId, PlanApprovalStatus.Approved)).ShouldBeFalse("the plan's run is gone");
    }

    [Fact]
    public async Task CancellingARunOfAnotherConversation_RejectsNothing()
    {
        var (_, claim, planId) = await AwaitingAsync();
        var mine = await Conversations(s => s.CreateAsync(Alice, 1, null, CancellationToken.None));

        var run = await Conversations(s => s.CancelAsync(mine.Id, claim.RunId, Alice, CancellationToken.None));

        run.ShouldBeNull();
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 1", planId)).ShouldBe(1);
        (await StatusOfRunAsync(claim.RunId)).ShouldBe("AwaitingApproval");
    }

    [Fact]
    public async Task ARunThatEndsCancelled_RejectsItsPendingApproval_OneThatEndsCompletedLeavesItAlone()
    {
        var (_, cancelled) = await RunningAsync();
        var (_, completed) = await RunningAsync(Alice + 1);
        var cancelledPlan = $"it-asst-{Guid.NewGuid():N}";
        var completedPlan = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(cancelledPlan, cancelled.RunId);
        await ApprovalAsync(completedPlan, completed.RunId, userId: Alice + 1);

        (await Runs(r => r.FinishAsync(cancelled.RunId, cancelled.Attempt, new RunOutcome(AssistantRunStatus.Cancelled), CancellationToken.None))).ShouldBeTrue();
        (await Runs(r => r.FinishAsync(completed.RunId, completed.Attempt, new RunOutcome(AssistantRunStatus.Completed), CancellationToken.None))).ShouldBeTrue();

        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 3 AND decided_by IS NULL", cancelledPlan)).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 1", completedPlan)).ShouldBe(1);
    }

    [Fact]
    public async Task AStaleFinishAsCancelled_RejectsNothing()
    {
        var (_, claim) = await RunningAsync();
        var planId = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(planId, claim.RunId);
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", claim.RunId);
        await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        (await Runs(r => r.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Cancelled), CancellationToken.None))).ShouldBeFalse();

        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1 AND status = 1", planId)).ShouldBe(1);
    }

    // ── Active set ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AWaitingRun_IsTheConversationsActiveRun_ASecondSendIsRefused_AndTheIndexSaysSo()
    {
        var (conversationId, claim, _) = await AwaitingAsync();

        (await Conversations(s => s.FindActiveRunAsync(conversationId, CancellationToken.None))).Status.ShouldBe(AssistantRunStatus.AwaitingApproval);
        await Should.ThrowAsync<AssistantRunActiveException>(() => Conversations(s => s.SendAsync(conversationId, Alice, "more", CancellationToken.None)));

        var raw = await Should.ThrowAsync<Npgsql.PostgresException>(() => SqlAsync("INSERT INTO assistant_run (id, conversation_id, status) VALUES (gen_random_uuid(), $1, 'Queued')", conversationId));

        raw.SqlState.ShouldBe("23505");
        claim.RunId.ShouldNotBe(Guid.Empty);
    }

    // ── Settling the wait ───────────────────────────────────────────────────

    [Fact]
    public async Task Resolving_ReplacesThePlaceholderInPlace_ClearsTheAwaitingState_AndWritesTheEvents()
    {
        var (conversationId, claim, planId) = await AwaitingAsync();

        await DecideAsync(planId, PlanApprovalStatus.Approved);

        var resumed = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));
        var resolution = new RunResolution(ModelMessage.FromToolResult("c2", "Applied: task 5"), [new RunEvent(AssistantEventKinds.ToolFinished, "{}")]);

        (await Runs(r => r.ResolveAwaitedAsync(resumed.RunId, resumed.Attempt, resolution, CancellationToken.None))).ShouldBeTrue();

        var messages = await Conversations(s => s.ListMessagesAsync(conversationId, CancellationToken.None));

        messages.Select(m => m.Role).ShouldBe(["user", "assistant", "tool"], "replaced, not appended");
        messages[2].Text.ShouldBe("Applied: task 5");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND awaiting_plan_id IS NULL AND awaiting_tool_call_id IS NULL AND awaiting_arguments_json IS NULL AND awaiting_until IS NULL", claim.RunId)).ShouldBe(1);
        (await Conversations(s => s.ListEventsAsync(claim.RunId, 2, 10, CancellationToken.None))).Select(e => e.Kind).ShouldBe([AssistantEventKinds.ToolFinished]);
    }

    [Fact]
    public async Task Resolving_OnlyReplacesTheNewestToolMessageOfThatCallId_ProviderIdsRepeatAcrossRuns()
    {
        var (conversationId, claim, planId) = await AwaitingAsync();
        var earlier = ModelMessage.FromToolResult("c2", "an old answer of another turn");

        await SqlAsync("INSERT INTO assistant_message (conversation_id, seq, role, content_json) VALUES ($1, 0, 'tool', $2)", conversationId, AssistantMessageJson.Serialize(earlier));
        await DecideAsync(planId, PlanApprovalStatus.Rejected);

        var resumed = await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        await Runs(r => r.ResolveAwaitedAsync(resumed.RunId, resumed.Attempt, new RunResolution(ModelMessage.FromToolResult("c2", "rejected"), []), CancellationToken.None));

        var messages = await Conversations(s => s.ListMessagesAsync(conversationId, CancellationToken.None));

        messages.Select(m => m.Text).ShouldBe(["an old answer of another turn", "deploy 1.0 to Dev", "Applying.", "rejected"]);
        claim.RunId.ShouldBe(resumed.RunId);
    }

    [Fact]
    public async Task Resolving_IsFenced_AStaleAttemptReplacesNothing()
    {
        var (conversationId, claim, planId) = await AwaitingAsync();

        await DecideAsync(planId, PlanApprovalStatus.Approved);
        await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));

        (await Runs(r => r.ResolveAwaitedAsync(claim.RunId, claim.Attempt, new RunResolution(ModelMessage.FromToolResult("c2", "stale"), [new RunEvent("tool.finished", "{}")]), CancellationToken.None))).ShouldBeFalse();

        (await Conversations(s => s.ListMessagesAsync(conversationId, CancellationToken.None))).Last().Text.ShouldStartWith("Waiting");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND awaiting_plan_id = $2", claim.RunId, planId)).ShouldBe(1);
    }

    [Fact]
    public async Task ARunTakenOverAfterACrashBeforeItSettled_IsClaimedAgainWithWhatItWaitedFor()
    {
        var (_, claim, planId) = await AwaitingAsync();

        await DecideAsync(planId, PlanApprovalStatus.Approved);
        await Runs(r => r.TryClaimAsync("pod-b", Lease, CancellationToken.None));
        await SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", claim.RunId);

        var takeover = await Runs(r => r.TryClaimAsync("pod-c", Lease, CancellationToken.None));

        takeover.RunId.ShouldBe(claim.RunId);
        takeover.Attempt.ShouldBe(3);
        takeover.Awaiting.PlanId.ShouldBe(planId);
    }

    // ── The conversation an approval came from ──────────────────────────────

    [Fact]
    public async Task AnApprovalAskedForByARun_ListsAndGetsItsConversation_OneWithoutARunHasNone()
    {
        var (conversationId, claim) = await RunningAsync();
        var asked = $"it-asst-{Guid.NewGuid():N}";
        var plain = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(asked, claim.RunId);
        await ApprovalAsync(plain, null);

        var listed = await Run<IPlanApprovals, Squid.Message.Response.PagedResult<Squid.Message.Models.Plans.PlanApprovalDto>>(a => a.ListPendingAsync(Alice, 1, new Squid.Message.Requests.Teams.ListTeamsRequest { Take = 50 }, CancellationToken.None));
        var got = await Run<IPlanApprovals, Squid.Message.Models.Plans.PlanApprovalDto>(a => a.GetAsync(asked, Alice, CancellationToken.None));

        listed.Items.Single(i => i.PlanId == asked).ConversationId.ShouldBe(conversationId);
        listed.Items.Single(i => i.PlanId == plain).ConversationId.ShouldBeNull();
        got.ConversationId.ShouldBe(conversationId);
        got.RunId.ShouldBe(claim.RunId);
    }

    [Fact]
    public async Task AnApprovalWhoseRunIsGone_HasNoConversation()
    {
        var planId = $"it-asst-{Guid.NewGuid():N}";

        await ApprovalAsync(planId, Guid.NewGuid());

        (await Run<IPlanApprovals, Squid.Message.Models.Plans.PlanApprovalDto>(a => a.GetAsync(planId, Alice, CancellationToken.None))).ConversationId.ShouldBeNull();
    }
}
