using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Enums.Assistant;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;
using Xunit.Abstractions;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema: what keeps the run engine alive through rolling deploys and shared use. A clean release queues the run again, so it is no takeover (five releases in a row fail nothing) while crashes
/// without a saved turn still end the run; a saved turn clears the takeover count; the claim prefers a run woken from an approval, then the person with the fewest runs in progress, then the oldest, with two workers never sharing a run, and
/// it still reads an index with 100,000 runs on the table; and a person's 11th run in progress is refused without leaving anything behind.
/// </summary>
public class AssistantRunResilienceIntegrationTests(ITestOutputHelper output) : IntegrationTestBase<AssistantRunResilienceIntegrationTests>("AssistantRunResilience", "squid_it_assistant_resilience")
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const int Alice = 1001;
    private const int Bob = 1002;
    private const int Carol = 1003;

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private async Task<string> StatusOfAsync(Guid runId) => (await Run<AssistantDb, List<string>>(db => db.QueryAsync("SELECT status FROM assistant_run WHERE id = $1", [runId], r => r.GetString(0), CancellationToken.None))).Single();

    private Task<ClaimedRun> ClaimAsync(string owner = "pod-a") => Runs(r => r.TryClaimAsync(owner, Lease, CancellationToken.None));

    // A conversation of the user's, one message sent: the queued run.
    private async Task<AssistantRunDto> QueuedAsync(int userId)
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, 1, null, CancellationToken.None));

        return (await Conversations(s => s.SendAsync(conversation.Id, userId, "hello", CancellationToken.None))).Run;
    }

    private Task AgeAsync(Guid runId, int minutes) => SqlAsync("UPDATE assistant_run SET created_date = now() - make_interval(mins => $2) WHERE id = $1", runId, minutes);

    private Task ExpireAsync(Guid runId) => SqlAsync("UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = $1", runId);

    private static readonly IReadOnlyList<ModelMessage> OneAnswer = [ModelMessage.FromAssistant("done")];

    // ── Rolling deploys: a clean release is no takeover ─────────────────────

    [Fact]
    public async Task ACleanRelease_QueuesTheRunAgain_WithNoOwner_AndTheNextClaimIsNotATakeover()
    {
        var queued = await QueuedAsync(Alice);
        var first = await ClaimAsync();

        (await Runs(r => r.ReleaseLeaseAsync(first.RunId, first.Attempt, CancellationToken.None))).ShouldBeTrue();

        (await StatusOfAsync(queued.Id)).ShouldBe("Queued");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND lease_owner IS NULL AND takeovers = 0", queued.Id)).ShouldBe(1);

        var second = await ClaimAsync("pod-b");

        second.Attempt.ShouldBe(2);
        second.Status.ShouldBe(AssistantRunStatus.Running);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND takeovers = 0", queued.Id)).ShouldBe(1, "the release was not a crash");
    }

    [Fact]
    public async Task FiveCleanReleasesInARow_NeverUseUpTheRun_ItIsStillClaimedAndNotFailed()
    {
        var queued = await QueuedAsync(Alice);

        for (var deploy = 1; deploy <= 5; deploy++)
        {
            var claim = await ClaimAsync($"pod-{deploy}");

            claim.ShouldNotBeNull($"deploy {deploy}");
            claim.Attempt.ShouldBe(deploy);
            (await Runs(r => r.ReleaseLeaseAsync(claim.RunId, claim.Attempt, CancellationToken.None))).ShouldBeTrue();
        }

        (await StatusOfAsync(queued.Id)).ShouldBe("Queued");
        (await ClaimAsync("pod-6")).Attempt.ShouldBe(6);
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Running' AND takeovers = 0 AND error_kind IS NULL", queued.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task CrashesWithNoSavedTurn_StillEndTheRun_AfterTheTakeoverLimit()
    {
        var queued = await QueuedAsync(Alice);
        var claim = await ClaimAsync();

        for (var crash = 0; crash < AssistantRunStore.MaxTakeovers; crash++)
        {
            await ExpireAsync(queued.Id);
            claim = await ClaimAsync($"pod-{crash}");

            claim.ShouldNotBeNull();
        }

        await ExpireAsync(queued.Id);

        (await ClaimAsync("pod-last")).ShouldBeNull("the run was taken over too often without making progress");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Failed' AND error_kind = 'AttemptsExhausted'", queued.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ASavedTurn_ClearsTheTakeovers_SoOnlyCrashesWithoutProgressCount()
    {
        var queued = await QueuedAsync(Alice);
        var claim = await ClaimAsync();

        for (var crash = 0; crash < AssistantRunStore.MaxTakeovers; crash++)
        {
            await ExpireAsync(queued.Id);
            claim = await ClaimAsync($"pod-{crash}");
        }

        (await CountAsync("SELECT takeovers FROM assistant_run WHERE id = $1", queued.Id)).ShouldBe(AssistantRunStore.MaxTakeovers);
        (await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, OneAnswer, new ModelUsage(1, 1), CancellationToken.None))).ShouldBeTrue();
        (await CountAsync("SELECT takeovers FROM assistant_run WHERE id = $1", queued.Id)).ShouldBe(0);

        await ExpireAsync(queued.Id);

        (await ClaimAsync("pod-after")).ShouldNotBeNull("with the count cleared the run is taken over again instead of failed");
    }

    [Fact]
    public async Task APause_ThatSavesATurn_ClearsTheTakeovers_Too()
    {
        var queued = await QueuedAsync(Alice);
        var claim = await ClaimAsync();

        await ExpireAsync(queued.Id);
        claim = await ClaimAsync("pod-b");

        var planId = $"it-resilience-{Guid.NewGuid():N}";

        await SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', $3, 3, 'Squid assistant')", planId, Alice, claim.RunId);

        var pause = new RunPause([ModelMessage.FromAssistant("Applying.", [new ModelToolCall("c2", "squid_apply_plan", "{}")]), ModelMessage.FromToolResult("c2", "Waiting")], new ModelUsage(1, 1), new AwaitingApproval(planId, "c2", "{}", DateTimeOffset.UtcNow.AddMinutes(10)), [new RunEvent(AssistantEventKinds.TurnCompleted, "{}")]);

        (await CountAsync("SELECT takeovers FROM assistant_run WHERE id = $1", queued.Id)).ShouldBe(1);
        (await Runs(r => r.PauseAsync(claim.RunId, claim.Attempt, pause, CancellationToken.None))).ShouldBeTrue();
        (await CountAsync("SELECT takeovers FROM assistant_run WHERE id = $1", queued.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task AReleasedRun_RefusesTheLateWritesOfTheWorkerThatReleasedIt_AndOfTheOneThatTookItOver()
    {
        var queued = await QueuedAsync(Alice);
        var first = await ClaimAsync();

        await Runs(r => r.ReleaseLeaseAsync(first.RunId, first.Attempt, CancellationToken.None));

        (await Runs(r => r.AppendEventsAsync(first.RunId, first.Attempt, [new RunEvent("text.delta", "{}")], CancellationToken.None))).ShouldBeFalse("it is Queued: nobody holds it");

        var second = await ClaimAsync("pod-b");

        (await Runs(r => r.AppendTurnAsync(first.RunId, first.Attempt, OneAnswer, new ModelUsage(1, 1), CancellationToken.None))).ShouldBeFalse();
        (await Runs(r => r.AppendTurnAsync(second.RunId, second.Attempt, OneAnswer, new ModelUsage(1, 1), CancellationToken.None))).ShouldBeTrue();
        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", queued.ConversationId)).ShouldBe(2);
    }

    [Fact]
    public async Task ReleasingARunThatIsBeingCancelled_KeepsItCancelling_SoItsNextWorkerEndsIt()
    {
        var queued = await QueuedAsync(Alice);
        var claim = await ClaimAsync();

        await Conversations(s => s.CancelAsync(queued.ConversationId, queued.Id, Alice, CancellationToken.None));

        (await Runs(r => r.ReleaseLeaseAsync(claim.RunId, claim.Attempt, CancellationToken.None))).ShouldBeTrue();
        (await StatusOfAsync(queued.Id)).ShouldBe("Cancelling");

        var next = await ClaimAsync("pod-b");

        next.Status.ShouldBe(AssistantRunStatus.Cancelling);
    }

    // ── A fair claim ────────────────────────────────────────────────────────

    [Fact]
    public async Task OnePersonsManyRuns_DoNotKeepAnotherPersonWaiting_TheFewestInProgressGoesFirst()
    {
        var alicesFirst = await QueuedAsync(Alice);
        var alicesSecond = await QueuedAsync(Alice);
        var alicesThird = await QueuedAsync(Alice);
        var bobs = await QueuedAsync(Bob);

        await AgeAsync(alicesFirst.Id, 40);
        await AgeAsync(alicesSecond.Id, 30);
        await AgeAsync(alicesThird.Id, 20);
        await AgeAsync(bobs.Id, 10);

        (await ClaimAsync()).RunId.ShouldBe(alicesFirst.Id, "nobody has a run in progress: the oldest");
        (await ClaimAsync()).RunId.ShouldBe(bobs.Id, "Alice has one in progress and Bob none: Bob's newer run goes before Alice's second");
        (await ClaimAsync()).RunId.ShouldBe(alicesSecond.Id, "now each has one: the oldest again");
        (await ClaimAsync()).RunId.ShouldBe(alicesThird.Id);
    }

    [Fact]
    public async Task WithEqualRunsInProgress_TheOldestGoesFirst()
    {
        var bobs = await QueuedAsync(Bob);
        var alices = await QueuedAsync(Alice);

        await AgeAsync(bobs.Id, 5);
        await AgeAsync(alices.Id, 50);

        (await ClaimAsync()).RunId.ShouldBe(alices.Id);
        (await ClaimAsync()).RunId.ShouldBe(bobs.Id);
    }

    [Fact]
    public async Task ARunWhoseWorkerDied_DoesNotCountAsInProgress_ForItsOwner()
    {
        var alicesDead = await QueuedAsync(Alice);
        var alicesNext = await QueuedAsync(Alice);
        var bobs = await QueuedAsync(Bob);

        await AgeAsync(alicesDead.Id, 40);
        await AgeAsync(alicesNext.Id, 30);
        await AgeAsync(bobs.Id, 20);

        await ClaimAsync();
        await ExpireAsync(alicesDead.Id);

        (await ClaimAsync("pod-b")).RunId.ShouldBe(alicesDead.Id, "its lease ran out, so it counts as nobody's work in progress, and it is the oldest");
    }

    [Fact]
    public async Task ARunWokenFromAnApproval_GoesBeforeNewerAndOlderNewRuns_EvenOfAPersonWithRunsInProgress()
    {
        var woken = await QueuedAsync(Alice);
        var alicesClaim = await ClaimAsync();
        var planId = $"it-resilience-{Guid.NewGuid():N}";

        await SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', $3, 3, 'Squid assistant')", planId, Alice, alicesClaim.RunId);

        var pause = new RunPause([ModelMessage.FromAssistant("Applying.", [new ModelToolCall("c2", "squid_apply_plan", "{}")]), ModelMessage.FromToolResult("c2", "Waiting")], new ModelUsage(1, 1), new AwaitingApproval(planId, "c2", "{}", DateTimeOffset.UtcNow.AddMinutes(10)), []);

        (await Runs(r => r.PauseAsync(alicesClaim.RunId, alicesClaim.Attempt, pause, CancellationToken.None))).ShouldBeTrue();

        var carolsOld = await QueuedAsync(Carol);
        var bobsOld = await QueuedAsync(Bob);

        await AgeAsync(carolsOld.Id, 500);
        await AgeAsync(bobsOld.Id, 400);
        await AgeAsync(woken.Id, 1);

        (await Run<IPlanApprovals, bool>(a => a.DecideAsync(planId, Alice, PlanApprovalStatus.Approved, CancellationToken.None))).ShouldBeTrue();

        var claimed = await ClaimAsync("pod-b");

        claimed.RunId.ShouldBe(woken.Id);
        claimed.Awaiting.ShouldNotBeNull("it settles what it waited for first");
    }

    [Fact]
    public async Task TwoWorkersClaimingAtOnce_NeverShareARun_AndEveryRunIsClaimedOnce_WhateverTheFairnessOrder()
    {
        const int runs = 30;
        var queued = new List<Guid>();

        for (var i = 0; i < runs; i++) queued.Add((await QueuedAsync(2000 + i % 6)).Id);

        var claimed = new System.Collections.Concurrent.ConcurrentBag<Guid>();

        async Task WorkerAsync(string name)
        {
            while (await ClaimAsync(name) is { } claim) claimed.Add(claim.RunId);
        }

        await Task.WhenAll(Task.Run(() => WorkerAsync("pod-a")), Task.Run(() => WorkerAsync("pod-b")));

        claimed.Count.ShouldBe(runs);
        claimed.Distinct().Count().ShouldBe(runs, "no run was handed to both workers");
        claimed.OrderBy(x => x).ShouldBe(queued.OrderBy(x => x));
    }

    [Fact]
    public async Task TheClaim_StillUsesTheActiveRunsIndex_WithAHundredThousandRunsOnTheTable()
    {
        await SqlAsync("INSERT INTO assistant_conversation (id, user_id, space_id) SELECT gen_random_uuid(), (g % 2000) + 1, 1 FROM generate_series(1, 100000) g");
        await SqlAsync("INSERT INTO assistant_run (id, conversation_id, status, attempt, created_date, finished_date) SELECT gen_random_uuid(), id, 'Completed', 1, now() - (random() * interval '60 days'), now() FROM assistant_conversation");
        await SqlAsync("UPDATE assistant_run SET status = 'Queued', attempt = 0, finished_date = NULL WHERE id IN (SELECT id FROM assistant_run ORDER BY id LIMIT 400)");
        await SqlAsync("UPDATE assistant_run SET status = 'Running', attempt = 1, finished_date = NULL, lease_owner = 'pod-x', lease_until = now() + interval '1 hour' WHERE id IN (SELECT id FROM assistant_run WHERE status = 'Completed' ORDER BY id LIMIT 100)");
        await SqlAsync("ANALYZE assistant_run");
        await SqlAsync("ANALYZE assistant_conversation");

        (await CountAsync("SELECT count(*) FROM assistant_run")).ShouldBe(100000);

        var plan = string.Join("\n", await Run<AssistantDb, List<string>>(db => db.QueryAsync("EXPLAIN " + AssistantRunStore.ClaimSql, ["pod-a", 30.0, true], r => r.GetString(0), CancellationToken.None)));

        output.WriteLine(plan);

        plan.ShouldContain("ix_assistant_run_claimable", Case.Sensitive, "the claim reads the partial index of the active runs");
        plan.ShouldNotContain("Seq Scan on assistant_run", Case.Sensitive, "never the whole table of finished runs");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var claimed = await ClaimAsync();

        clock.Stop();
        output.WriteLine($"claim took {clock.ElapsedMilliseconds} ms");

        claimed.ShouldNotBeNull();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    // ── A person's limit ────────────────────────────────────────────────────

    private async Task<List<Guid>> ConversationsOfAsync(int userId, int count)
    {
        var ids = new List<Guid>();

        for (var i = 0; i < count; i++) ids.Add((await Conversations(s => s.CreateAsync(userId, 1, null, CancellationToken.None))).Id);

        return ids;
    }

    [Fact]
    public async Task ThePersonsEleventhRunInProgress_IsRefused_WithNothingLeftBehind_AndAnotherPersonIsUnaffected()
    {
        var conversations = await ConversationsOfAsync(Alice, AssistantConversationStore.MaxActiveRunsPerUser + 1);

        foreach (var id in conversations.Take(AssistantConversationStore.MaxActiveRunsPerUser)) await Conversations(s => s.SendAsync(id, Alice, "hello", CancellationToken.None));

        var refused = await Should.ThrowAsync<AssistantTooManyRunsException>(() => Conversations(s => s.SendAsync(conversations.Last(), Alice, "one too many", CancellationToken.None)));

        refused.Limit.ShouldBe(10);
        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", conversations.Last())).ShouldBe(0, "the message was rolled back with the run");
        (await CountAsync("SELECT count(*) FROM assistant_run WHERE conversation_id = $1", conversations.Last())).ShouldBe(0);

        await QueuedAsync(Bob);
    }

    [Fact]
    public async Task OnceARunEnds_ThePersonMaySendAgain()
    {
        var conversations = await ConversationsOfAsync(Alice, AssistantConversationStore.MaxActiveRunsPerUser + 1);
        var runs = new List<AssistantRunDto>();

        foreach (var id in conversations.Take(AssistantConversationStore.MaxActiveRunsPerUser)) runs.Add((await Conversations(s => s.SendAsync(id, Alice, "hello", CancellationToken.None))).Run);

        await Should.ThrowAsync<AssistantTooManyRunsException>(() => Conversations(s => s.SendAsync(conversations.Last(), Alice, "again", CancellationToken.None)));

        await Conversations(s => s.CancelAsync(runs[0].ConversationId, runs[0].Id, Alice, CancellationToken.None));

        (await Conversations(s => s.SendAsync(conversations.Last(), Alice, "now there is room", CancellationToken.None))).Run.ShouldNotBeNull();
    }

    [Fact]
    public async Task AConversationThatAlreadyHasARun_StillAnswersRunActive_NotTheLimit()
    {
        var conversations = await ConversationsOfAsync(Alice, AssistantConversationStore.MaxActiveRunsPerUser);

        foreach (var id in conversations) await Conversations(s => s.SendAsync(id, Alice, "hello", CancellationToken.None));

        await Should.ThrowAsync<AssistantRunActiveException>(() => Conversations(s => s.SendAsync(conversations[0], Alice, "again", CancellationToken.None)));
    }

    [Fact]
    public async Task SendsAtOnceFromManyConversations_NeverGoPastTheLimit()
    {
        var conversations = await ConversationsOfAsync(Alice, 16);

        var outcomes = await Task.WhenAll(conversations.Select(id => Task.Run(async () =>
        {
            try
            {
                await Conversations(s => s.SendAsync(id, Alice, "hello", CancellationToken.None));

                return true;
            }
            catch (AssistantTooManyRunsException)
            {
                return false;
            }
        })));

        outcomes.Count(o => o).ShouldBe(AssistantConversationStore.MaxActiveRunsPerUser, "the sends of one person are serialised, so the limit is exact");
        (await CountAsync("SELECT count(*) FROM assistant_run r JOIN assistant_conversation c ON c.id = r.conversation_id WHERE c.user_id = $1", Alice)).ShouldBe(AssistantConversationStore.MaxActiveRunsPerUser);
    }

    // ── The last turn and the end of the run are one write ──────────────────

    [Fact]
    public async Task CompletingWithTheLastTurn_SavesTheAnswer_ItsEvents_AndFinishesTheRun_InOneTransaction()
    {
        var queued = await QueuedAsync(Alice);
        var claim = await ClaimAsync();

        (await Runs(r => r.CompleteWithTurnAsync(claim.RunId, claim.Attempt, OneAnswer, new ModelUsage(7, 3), [new RunEvent(AssistantEventKinds.TurnCompleted, "{\"turn\":1}")], CancellationToken.None))).ShouldBeTrue();

        (await CountAsync("SELECT count(*) FROM assistant_run WHERE id = $1 AND status = 'Completed' AND input_tokens = 7 AND output_tokens = 3 AND finished_date IS NOT NULL AND error_kind IS NULL", queued.Id)).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1 AND role = 'assistant'", queued.ConversationId)).ShouldBe(1);

        var events = await Conversations(s => s.ListEventsAsync(queued.Id, 0, 10, CancellationToken.None));

        events.Select(e => e.Kind).ShouldBe([AssistantEventKinds.TurnCompleted, AssistantEventKinds.RunFinished]);
        events[1].PayloadJson.ShouldContain("\"status\":\"Completed\"");
        (await ClaimAsync("pod-b")).ShouldBeNull("a finished run is not claimed again, so nobody asks the model for its answer a second time");
    }

    [Fact]
    public async Task CompletingWithTheLastTurn_ByAnAttemptThatLostTheRun_WritesNothing_NotTheAnswerNotTheEnd()
    {
        var queued = await QueuedAsync(Alice);
        var stale = await ClaimAsync();

        await ExpireAsync(queued.Id);

        var holder = await ClaimAsync("pod-b");

        (await Runs(r => r.CompleteWithTurnAsync(stale.RunId, stale.Attempt, OneAnswer, new ModelUsage(7, 3), [new RunEvent(AssistantEventKinds.TurnCompleted, "{}")], CancellationToken.None))).ShouldBeFalse();

        (await CountAsync("SELECT count(*) FROM assistant_message WHERE conversation_id = $1", queued.ConversationId)).ShouldBe(1);
        (await CountAsync("SELECT count(*) FROM assistant_event WHERE run_id = $1", queued.Id)).ShouldBe(0);
        (await StatusOfAsync(queued.Id)).ShouldBe("Running");
        holder.Attempt.ShouldBe(2);
    }
}
