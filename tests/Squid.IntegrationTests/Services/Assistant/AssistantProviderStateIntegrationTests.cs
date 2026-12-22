using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema: the provider state of a message is saved in <c>assistant_message.content_json</c> with the message and loaded back identical (a run replays it from there), a message saved
/// before provider state existed loads unchanged, and what a person reads from the same rows never carries it.
/// </summary>
public class AssistantProviderStateIntegrationTests : IntegrationTestBase<AssistantProviderStateIntegrationTests>
{
    private const int Alice = 101;
    private const string Canary = "provider-state-canary-77b2";

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    public AssistantProviderStateIntegrationTests() : base("AssistantProviderState", "squid_it_assistant_provider_state")
    {
        Run<AssistantDb>(db => db.ExecuteAsync("DELETE FROM assistant_conversation", [], CancellationToken.None)).GetAwaiter().GetResult();
    }

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private async Task<(ClaimedRun Claim, Guid ConversationId)> ClaimedAsync()
    {
        var conversation = await Conversations(s => s.CreateAsync(Alice, 1, null, CancellationToken.None));

        await Conversations(s => s.SendAsync(conversation.Id, Alice, "hello", CancellationToken.None));

        return (await Runs(r => r.TryClaimAsync("pod-a", Lease, CancellationToken.None)), conversation.Id);
    }

    [Fact]
    public async Task ProviderState_IsSavedWithTheMessage_AndLoadedBackIdentical_EvenWhenLargeAndFullOfSpecialCharacters()
    {
        var (claim, conversationId) = await ClaimedAsync();
        var blocks = JsonSerializer.Serialize(new[] { new { type = "thinking", thinking = "line one\n\"quoted\" \\ back 你好 \t", signature = Canary + new string('S', 300_000) } });
        var state = new ModelProviderState("anthropic", "claude-sonnet-5-5", blocks);
        var call = new ModelToolCall("toolu_1", "echo", "{}");

        (await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [ModelMessage.FromAssistant("Calling.", [call], state), ModelMessage.FromToolResult("toolu_1", "ok")], new ModelUsage(1, 1), CancellationToken.None))).ShouldBeTrue();

        var loaded = await Runs(r => r.LoadMessagesAsync(conversationId, CancellationToken.None));

        loaded.Select(m => m.Role.ToString()).ShouldBe(["User", "Assistant", "ToolResult"]);
        loaded[1].ProviderState.ShouldBe(state);
        loaded[1].ToolCalls.Single().ShouldBe(call);
        loaded[0].ProviderState.ShouldBeNull();
        loaded[2].ProviderState.ShouldBeNull();
    }

    [Fact]
    public async Task AMessageSavedBeforeProviderStateExisted_LoadsUnchanged_AndCanBeSavedAgain()
    {
        var (claim, conversationId) = await ClaimedAsync();
        const string old = "{\"Role\":1,\"Text\":\"an old answer\",\"ToolCalls\":[{\"Id\":\"c1\",\"Name\":\"echo\",\"ArgumentsJson\":\"{}\"}],\"ToolCallId\":null,\"IsError\":false}";

        await SqlAsync("INSERT INTO assistant_message (conversation_id, seq, role, content_json) SELECT $1, COALESCE(MAX(seq), 0) + 1, 'assistant', $2 FROM assistant_message WHERE conversation_id = $1", conversationId, old);

        var loaded = await Runs(r => r.LoadMessagesAsync(conversationId, CancellationToken.None));

        loaded[1].Text.ShouldBe("an old answer");
        loaded[1].ToolCalls.Single().Id.ShouldBe("c1");
        loaded[1].ProviderState.ShouldBeNull();
        loaded[1].ToolCalls.Single().ArgumentsError.ShouldBeNull();

        (await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [loaded[1]], new ModelUsage(1, 1), CancellationToken.None))).ShouldBeTrue();
    }

    [Fact]
    public async Task WhatAPersonReadsFromTheSameRows_NeverCarriesTheProviderState()
    {
        var (claim, conversationId) = await ClaimedAsync();

        await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [ModelMessage.FromAssistant("the answer", null, new ModelProviderState("openai-chat", "deepseek-chat", $"{{\"reasoning_content\":\"{Canary}\"}}"))], new ModelUsage(1, 1), CancellationToken.None));

        var shown = await Conversations(s => s.ListMessagesAsync(conversationId, CancellationToken.None));

        JsonSerializer.Serialize(shown).ShouldNotContain(Canary);
        shown.Last().Text.ShouldBe("the answer");
    }

    [Fact]
    public async Task AToolCallWhoseArgumentsWereInvalid_IsStoredAsAnEmptyObjectWithItsError_AndLoadsBack()
    {
        var (claim, conversationId) = await ClaimedAsync();
        var call = ModelToolArguments.ToCall("c1", "echo", "{\"a\":1,\"a\":2}");

        await Runs(r => r.AppendTurnAsync(claim.RunId, claim.Attempt, [ModelMessage.FromAssistant(null, [call]), ModelMessage.FromToolResult("c1", call.ArgumentsError, true)], new ModelUsage(1, 1), CancellationToken.None));

        var loaded = (await Runs(r => r.LoadMessagesAsync(conversationId, CancellationToken.None)))[1].ToolCalls.Single();

        loaded.ArgumentsJson.ShouldBe("{}");
        loaded.ArgumentsError.ShouldBe(call.ArgumentsError);
    }
}
