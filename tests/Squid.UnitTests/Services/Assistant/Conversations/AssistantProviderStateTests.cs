using System.Linq;
using System.Text.Json;
using Squid.Api.Assistant.Runs;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Conversations;

/// <summary>Provider state is the model's own business: stored with the message, counted in the trim budget, and never shown to a person.</summary>
public class AssistantProviderStateTests
{
    private const string Canary = "provider-state-canary-9c1e";

    private static ModelProviderState State(int chars = 40) => new("anthropic", "claude-sonnet-5-5", Canary + new string('s', chars));

    [Fact]
    public void TheStoredMessage_KeepsItsProviderState()
    {
        var message = ModelMessage.FromAssistant("hi", null, State());

        var loaded = AssistantMessageJson.Deserialize(AssistantMessageJson.Serialize(message));

        loaded.ProviderState.ShouldBe(message.ProviderState);
    }

    [Fact]
    public void AMessageStoredBeforeProviderStateExisted_LoadsUnchanged()
    {
        const string old = "{\"Role\":1,\"Text\":\"hello\",\"ToolCalls\":[{\"Id\":\"c\",\"Name\":\"echo\",\"ArgumentsJson\":\"{}\"}],\"ToolCallId\":null,\"IsError\":false}";

        var loaded = AssistantMessageJson.Deserialize(old);

        loaded.Text.ShouldBe("hello");
        loaded.ToolCalls.Single().Name.ShouldBe("echo");
        loaded.ProviderState.ShouldBeNull();
        AssistantMessageJson.Serialize(loaded).ShouldContain("\"ProviderState\":null");
    }

    [Fact]
    public void TheMessageAPersonReads_NeverCarriesProviderState()
    {
        var dto = AssistantMessageJson.ToDto(3, ModelMessage.FromAssistant("hi", null, State()), DateTimeOffset.UtcNow);

        JsonSerializer.Serialize(dto).ShouldNotContain(Canary);
        typeof(AssistantMessageDto).GetProperties().Select(p => p.Name).ShouldNotContain(n => n.Contains("Provider", StringComparison.OrdinalIgnoreCase));
        typeof(AssistantToolCallDto).GetProperties().Select(p => p.Name).ShouldNotContain(n => n.Contains("Provider", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProviderState_CountsInTheTrimBudget()
    {
        var plain = ModelMessage.FromAssistant("hi");
        var withState = ModelMessage.FromAssistant("hi", null, State(4_000));

        AssistantConversationTrimmer.Size(withState).ShouldBeGreaterThanOrEqualTo(AssistantConversationTrimmer.Size(plain) + 1_000);
    }

    [Fact]
    public void ATurnWhoseStateIsLarge_IsDroppedWithItsTurn_WhenTheBudgetIsMet()
    {
        var turn = new List<ModelMessage> { ModelMessage.FromUser("old"), ModelMessage.FromAssistant("answer", null, State(20_000)), ModelMessage.FromUser("new"), ModelMessage.FromAssistant("answer")};

        var kept = AssistantConversationTrimmer.Trim(turn, 2_000, CancellationToken.None);

        kept.Select(m => m.Text).ShouldBe(["new", "answer"]);
    }

    [Fact]
    public void ProviderState_IsMarkedNotLogged_AndTheServersLogSerializerWritesOnlyANoteOfIt()
    {
        typeof(ModelMessage).GetProperty(nameof(ModelMessage.ProviderState))!.IsDefined(typeof(Squid.Message.Attributes.NotLoggedAttribute), true).ShouldBeTrue();
        typeof(ModelProviderState).GetProperty(nameof(ModelProviderState.Data))!.IsDefined(typeof(Squid.Message.Attributes.NotLoggedAttribute), true).ShouldBeTrue();

        var options = new JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver { Modifiers = { Squid.Core.Middlewares.Logging.NotLoggedJson.ReplaceWithSize } } };
        var logged = JsonSerializer.Serialize(ModelMessage.FromAssistant("hi", null, State()), options);

        logged.ShouldNotContain(Canary);
        logged.ShouldContain("not logged");
    }
}
