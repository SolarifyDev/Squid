using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema: deleting a conversation removes it with its messages, runs, events and the approvals its runs left (plan_approval has no foreign key to the run, so the store
/// removes them by id), refuses while a run is active, and never touches another conversation, another person's or another space's. A space that is deleted takes every conversation of it, active runs included.
/// </summary>
public class AssistantConversationDeletionIntegrationTests : IntegrationTestBase<AssistantConversationDeletionIntegrationTests>
{
    private const int Alice = 401;
    private const int Bob = 402;

    public AssistantConversationDeletionIntegrationTests() : base("AssistantConversationDeletion", "squid_it_assistant_deletion")
    {
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_conversation", [], CancellationToken.None)).GetAwaiter().GetResult();
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM plan_approval WHERE run_id IS NOT NULL OR plan_id LIKE 'it-del-%'", [], CancellationToken.None)).GetAwaiter().GetResult();
    }

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private Task DeleteAsync(Guid conversationId, int userId) => Conversations(async s =>
    {
        await s.DeleteAsync(conversationId, userId, CancellationToken.None);

        return 0;
    });

    private Task<long> RowsOfAsync(Guid conversationId) => CountAsync("SELECT (SELECT count(*) FROM assistant_conversation WHERE id = $1) + (SELECT count(*) FROM assistant_message WHERE conversation_id = $1) + (SELECT count(*) FROM assistant_run WHERE conversation_id = $1) + (SELECT count(*) FROM assistant_event e JOIN assistant_run r ON r.id = e.run_id WHERE r.conversation_id = $1)", conversationId);

    private Task ApprovalAsync(string planId, Guid runId, int spaceId = 1) => SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin, requester_label) VALUES ($1, $2, 0, $3, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', $4, 3, 'Squid assistant')", planId, Alice, spaceId, runId);

    // A conversation with a message, a run (ended Cancelled unless told otherwise), an event of that run and a pending approval the run left.
    private async Task<(AssistantConversationDto Conversation, Guid RunId, string PlanId)> ConversationAsync(int userId = Alice, int spaceId = 1, bool endRun = true)
    {
        var conversation = await Conversations(s => s.CreateAsync(userId, spaceId, null, CancellationToken.None));
        var sent = await Conversations(s => s.SendAsync(conversation.Id, userId, "a private question", CancellationToken.None));
        var planId = $"it-del-{Guid.NewGuid():N}";

        if (endRun) await Conversations(s => s.CancelAsync(conversation.Id, sent.Run.Id, userId, CancellationToken.None));

        await ApprovalAsync(planId, sent.Run.Id, spaceId);

        return (conversation, sent.Run.Id, planId);
    }

    [Fact]
    public async Task Delete_RemovesTheConversation_ItsMessagesRunsAndEvents_AndTheApprovalItsRunLeft()
    {
        var gone = await ConversationAsync();

        (await RowsOfAsync(gone.Conversation.Id)).ShouldBeGreaterThanOrEqualTo(4, "the scenario has a conversation, a message, a run and its final event");
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1", gone.PlanId)).ShouldBe(1);

        await DeleteAsync(gone.Conversation.Id, Alice);

        (await RowsOfAsync(gone.Conversation.Id)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1", gone.PlanId)).ShouldBe(0, "a pending approval of a deleted conversation must not outlive it");
    }

    [Fact]
    public async Task Delete_LeavesEveryOtherConversationAndApprovalAlone()
    {
        var gone = await ConversationAsync();
        var sameUser = await ConversationAsync();
        var otherUser = await ConversationAsync(Bob);
        var unrelated = $"it-del-{Guid.NewGuid():N}";

        await SqlAsync("INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, requester_origin) VALUES ($1, $2, 0, 1, repeat('a', 64), 'fp', '{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}'::jsonb, 1, now() + interval '10 minutes', 1)", unrelated, Alice);

        await DeleteAsync(gone.Conversation.Id, Alice);

        (await RowsOfAsync(sameUser.Conversation.Id)).ShouldBeGreaterThanOrEqualTo(4);
        (await RowsOfAsync(otherUser.Conversation.Id)).ShouldBeGreaterThanOrEqualTo(4);
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = ANY($1)", (object)new[] { sameUser.PlanId, otherUser.PlanId, unrelated })).ShouldBe(3);
    }

    [Theory]
    [InlineData("Queued")]
    [InlineData("Running")]
    [InlineData("Cancelling")]
    [InlineData("AwaitingApproval")]
    public async Task Delete_WhileARunIsActive_IsRefused_AndRemovesNothing(string status)
    {
        var active = await ConversationAsync(endRun: false);

        await SqlAsync("UPDATE assistant_run SET status = $2 WHERE id = $1", active.RunId, status);

        var refused = await Should.ThrowAsync<AssistantRunActiveException>(() => DeleteAsync(active.Conversation.Id, Alice));

        refused.ConversationId.ShouldBe(active.Conversation.Id);
        (await RowsOfAsync(active.Conversation.Id)).ShouldBeGreaterThanOrEqualTo(3);
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1", active.PlanId)).ShouldBe(1);
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task Delete_AfterTheRunEnded_Works_WhateverHowItEnded(string status)
    {
        var ended = await ConversationAsync();

        await SqlAsync("UPDATE assistant_run SET status = $2 WHERE id = $1", ended.RunId, status);
        await DeleteAsync(ended.Conversation.Id, Alice);

        (await RowsOfAsync(ended.Conversation.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task Delete_OfSomeoneElsesConversation_OrOneThatIsNotThere_IsNotFound_AndRemovesNothing()
    {
        var alices = await ConversationAsync();

        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => DeleteAsync(alices.Conversation.Id, Bob));
        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => DeleteAsync(Guid.NewGuid(), Alice));

        (await RowsOfAsync(alices.Conversation.Id)).ShouldBeGreaterThanOrEqualTo(4);
    }

    [Fact]
    public async Task ASendRacingADelete_EndsOneOfTwoWays_NeverWithARunLeftBehindForADeletedConversation()
    {
        var target = await ConversationAsync();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            try
            {
                if (i == 4) await DeleteAsync(target.Conversation.Id, Alice);
                else await Conversations(s => s.SendAsync(target.Conversation.Id, Alice, $"racing {i}", CancellationToken.None));

                return "ok";
            }
            catch (AssistantConversationNotFoundException) { return "not found"; }
            catch (AssistantRunActiveException) { return "active"; }
        })));

        outcomes.ShouldAllBe(o => o == "ok" || o == "not found" || o == "active");
        (await CountAsync("SELECT count(*) FROM assistant_run r WHERE NOT EXISTS (SELECT 1 FROM assistant_conversation c WHERE c.id = r.conversation_id)")).ShouldBe(0);
    }

    [Fact]
    public async Task DeleteBySpace_RemovesEveryConversationOfTheSpace_WhoeverOwnsIt_AndWhateverItsRunDoes()
    {
        var active = await ConversationAsync(Alice, 55, endRun: false);
        var ended = await ConversationAsync(Bob, 55);
        var otherSpace = await ConversationAsync(Alice, 56);

        await Run<AssistantDb, IAssistantConversationStore>(async (db, s) =>
        {
            await using var connection = await db.OpenAsync(CancellationToken.None);
            await using var transaction = await connection.BeginTransactionAsync();

            await s.DeleteBySpaceAsync(55, transaction, CancellationToken.None);
            await transaction.CommitAsync();
        });

        (await RowsOfAsync(active.Conversation.Id)).ShouldBe(0);
        (await RowsOfAsync(ended.Conversation.Id)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = ANY($1)", (object)new[] { active.PlanId, ended.PlanId })).ShouldBe(0);
        (await RowsOfAsync(otherSpace.Conversation.Id)).ShouldBeGreaterThanOrEqualTo(4);
        (await CountAsync("SELECT count(*) FROM plan_approval WHERE plan_id = $1", otherSpace.PlanId)).ShouldBe(1);
    }
}
