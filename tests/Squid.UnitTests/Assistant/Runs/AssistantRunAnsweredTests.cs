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

/// <summary>A run is never asked for twice: the last turn and the end of the run are one write, and a run taken over whose conversation already ends with the model's answer is finished without calling the model.</summary>
public class AssistantRunAnsweredTests
{
    private readonly InMemoryRunStore _store = new();
    private readonly FakeAssistantModelDataProvider _settings = new();
    private readonly RunGateKit _gate;
    private readonly ScriptedToolExecutor _tools = new(_ => new AssistantToolResult("ran", false, null));
    private ScriptedModel _model = new((_, _) => ScriptedModel.Text("an answer"));

    public AssistantRunAnsweredTests()
    {
        _gate = new RunGateKit(_settings);
        _settings.SaveAsync(new AssistantModelSettings { Enabled = true, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(new AssistantModelOptions()) }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task RunAsync(int attempt = 2)
    {
        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        _store.HeldAttempt = attempt;

        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);

        await new AssistantRunExecution(_store, _settings, new ModelClientRegistry([_model]), _tools, catalog, space.Object, _gate.Gate, new Mock<IPlanApprovals>().Object, new ImmediateRetryPacing(), new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake()).RunAsync(new ClaimedRun(Guid.NewGuid(), Guid.NewGuid(), attempt, AssistantRunStatus.Running), CancellationToken.None);
    }

    [Fact]
    public async Task ARunWhoseConversationEndsWithTheAnswer_IsFinishedCompleted_WithoutCallingTheModel()
    {
        _store.Messages.AddRange([ModelMessage.FromUser("hi"), ModelMessage.FromAssistant("Hello there.")]);

        await RunAsync();

        _model.Requests.ShouldBeEmpty("a second answer, or a provider refusing a conversation that ends with an assistant message");
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
        _store.Messages.Count.ShouldBe(2);
        _store.Kinds.ShouldBe([AssistantEventKinds.RunResumed]);
    }

    [Fact]
    public async Task AConversationThatEndsWithAToolResult_IsAnsweredByTheModel_AsAResumedApprovalIs()
    {
        _store.Messages.AddRange([ModelMessage.FromUser("apply it"), ModelMessage.FromAssistant("Applying.", [new ModelToolCall("c1", "squid_call_read", "{}")]), ModelMessage.FromToolResult("c1", "applied")]);

        await RunAsync();

        _model.Requests.Count.ShouldBe(1);
        _store.Messages.Last().Text.ShouldBe("an answer");
    }

    [Fact]
    public async Task AConversationThatEndsWithTheUsersMessage_IsAnsweredByTheModel_ThoughItsLastTurnEndedWithNoText()
    {
        _store.Messages.Add(ModelMessage.FromUser("hi"));

        await RunAsync(attempt: 1);

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
    }

    [Fact]
    public async Task AnAssistantMessageThatCarriesToolCalls_IsNotAnAnswer_TheCallsAreStillToBeAnswered()
    {
        _store.Messages.AddRange([ModelMessage.FromUser("hi"), ModelMessage.FromAssistant("Looking.", [new ModelToolCall("c1", "squid_call_read", "{}")])]);

        await RunAsync();

        _model.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheLastTurnAndTheEndOfTheRun_AreOneWrite()
    {
        _store.Messages.Add(ModelMessage.FromUser("hi"));

        await RunAsync(attempt: 1);

        _store.CompletedWithTurn.ShouldBe(1);
        _store.Kinds.ShouldBe([AssistantEventKinds.RunStarted, AssistantEventKinds.TextDelta, AssistantEventKinds.TurnCompleted]);
        _store.Messages.Last().Text.ShouldBe("an answer");
    }

    [Fact]
    public async Task ATurnThatAsksForATool_IsNotTheLastTurn_ItIsSavedAloneAndTheRunGoesOn()
    {
        _store.Messages.Add(ModelMessage.FromUser("hi"));
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, new ModelToolCall("c1", "squid_call_read", "{}")) : ScriptedModel.Text("done"));

        await RunAsync(attempt: 1);

        _store.CompletedWithTurn.ShouldBe(1, "only the answer's turn finishes the run");
        _store.Turns.ShouldBe(2);
    }

    [Fact]
    public async Task AWorkerThatLostTheRun_AtTheLastWrite_WritesNothing_AndEndsNothing()
    {
        _store.Messages.Add(ModelMessage.FromUser("hi"));
        _store.BeforeTurnWrite = () => _store.HeldAttempt = 9;

        await RunAsync(attempt: 1);

        _store.Outcome.ShouldBeNull();
        _store.Messages.Count.ShouldBe(1);
    }
}
