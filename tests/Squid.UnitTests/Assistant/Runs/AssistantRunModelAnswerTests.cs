using System.Linq;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>What the run does with what the model's answer carries beyond text: arguments that were not valid JSON, and provider state.</summary>
public class AssistantRunModelAnswerTests
{
    private static async Task<(InMemoryRunStore Store, ScriptedToolExecutor Tools)> RunAsync(ScriptedModel model)
    {
        var store = new InMemoryRunStore();
        var settings = new FakeAssistantModelDataProvider();
        var tools = new ScriptedToolExecutor(_ => new AssistantToolResult("ran", false, null));

        store.Messages.Add(ModelMessage.FromUser("go"));
        await settings.SaveAsync(new AssistantModelSettings { Enabled = true, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(new AssistantModelOptions()) }, CancellationToken.None);

        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);
        var execution = new AssistantRunExecution(store, settings, new ModelClientRegistry([model]), tools, catalog, space.Object, new RunGateKit(settings).Gate, new Mock<IPlanApprovals>().Object, new ImmediateRetryPacing(), new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake());

        await execution.RunAsync(new ClaimedRun(Guid.NewGuid(), Guid.NewGuid(), 1, AssistantRunStatus.Running), CancellationToken.None);

        return (store, tools);
    }

    [Fact]
    public async Task ACallWithInvalidArguments_IsAnsweredWithAToolError_TheToolDoesNotRun_AndTheModelSeesTheErrorOnItsNextTurn()
    {
        var bad = ModelToolArguments.ToCall("c1", "squid_call_read", "{\"a\":1,\"a\":2}");
        var model = new ScriptedModel((turn, _) => turn == 1 ? ScriptedModel.ToolCalls(null, bad) : ScriptedModel.Text("sorry, retrying"));

        var (store, tools) = await RunAsync(model);

        tools.Calls.ShouldBeEmpty("the tool must not run with arguments that were never valid");
        store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));

        var result = store.Messages.Single(m => m.Role == ModelRole.ToolResult);

        result.IsError.ShouldBeTrue();
        result.Text.ShouldBe(bad.ArgumentsError);
        model.Requests[1].Messages.Last().Text.ShouldContain("not valid JSON");
    }

    [Fact]
    public async Task ProviderState_IsSavedWithTheAnswer_AndSentBackOnTheNextCallOfTheTurn()
    {
        var state = new ModelProviderState("scripted", "m", "[{\"type\":\"thinking\",\"thinking\":\"hmm\",\"signature\":\"sig\"}]");
        var call = ModelToolArguments.ToCall("c1", "squid_call_read", "{}");
        var model = new ScriptedModel((turn, _) => turn == 1 ? Finish(ModelMessage.FromAssistant(null, [call], state), ModelStopReason.ToolUse) : ScriptedModel.Text("done"));

        var (store, _) = await RunAsync(model);

        store.Messages.Single(m => m.Role == ModelRole.Assistant && m.ToolCalls.Count == 1).ProviderState.ShouldBe(state);
        model.Requests[1].Messages.Single(m => m.ToolCalls.Count == 1).ProviderState.ShouldBe(state);
    }

    [Fact]
    public async Task AnAnswerCutOffByTheOutputLimit_ThatCannotBeContinued_IsSavedWithoutItsProviderState_ItsThinkingIsUnfinished()
    {
        var state = new ModelProviderState("scripted", "m", "[{\"type\":\"thinking\",\"thinking\":\"cut\",\"signature\":\"\"}]");
        var model = new ScriptedModel((n, _) => n == 1 ? Finish(ModelMessage.FromAssistant("partial", null, state), ModelStopReason.MaxTokens) : Finish(ModelMessage.FromAssistant(null), ModelStopReason.MaxTokens));

        var (store, _) = await RunAsync(model);

        store.Messages.Last().Text.ShouldBe("partial");
        store.Messages.Last().ProviderState.ShouldBeNull();
    }

    private static IEnumerable<ModelStreamEvent> Finish(ModelMessage message, ModelStopReason stop)
    {
        foreach (var call in message.ToolCalls) yield return new ModelToolCallCompleted(call);

        yield return new ModelFinished(message, stop, new ModelUsage(10, 5));
    }
}
