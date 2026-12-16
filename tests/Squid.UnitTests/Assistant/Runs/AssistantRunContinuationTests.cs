using System.Linq;
using System.Text.Json;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>An answer the output limit cut off is carried and continued with a request-only message: one answer on screen, one message saved, tool calls of a cut-off answer never run, and no endless loop.</summary>
public class AssistantRunContinuationTests
{
    private readonly InMemoryRunStore _store = new();
    private readonly FakeAssistantModelDataProvider _settings = new();
    private readonly RunGateKit _gate;
    private readonly Mock<IPlanApprovals> _approvals = new();
    private readonly ImmediateRetryPacing _pacing = new();
    private readonly ScriptedToolExecutor _tools = new(_ => new AssistantToolResult("projects: alpha, beta", false, null));
    private readonly ClaimedRun _claim = new(Guid.NewGuid(), Guid.NewGuid(), 1, AssistantRunStatus.Running);

    private ScriptedModel _model;

    public AssistantRunContinuationTests()
    {
        _store.Messages.Add(ModelMessage.FromUser("what projects exist"));
        _gate = new RunGateKit(_settings);

        Configure(new AssistantModelOptions { MaxOutputTokens = 50 });
    }

    private void Configure(AssistantModelOptions options) => _settings.SaveAsync(new AssistantModelSettings { Enabled = true, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(options) }, CancellationToken.None).GetAwaiter().GetResult();

    private async Task RunAsync()
    {
        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);

        await new AssistantRunExecution(_store, _settings, new ModelClientRegistry([_model]), _tools, catalog, space.Object, _gate.Gate, _approvals.Object, _pacing, new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake()).RunAsync(_claim, CancellationToken.None);
    }

    private static IEnumerable<ModelStreamEvent> Cut(string text) => ScriptedModel.Text(text, ModelStopReason.MaxTokens);

    [Fact]
    public async Task ACutOffAnswer_IsContinued_OneMessageIsSaved_AndTheCostOfBothCallsIsKept()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Cut("The projects are alp") : ScriptedModel.Text("ha and beta."));

        await RunAsync();

        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
        _store.Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant]);
        _store.Messages.Last().Text.ShouldBe("The projects are alpha and beta.");
        _store.Usage.ShouldBe(new ModelUsage(20, 10));
        _store.Kinds.Count(k => k == AssistantEventKinds.TurnCompleted).ShouldBe(1, "the person sees one answer");
    }

    [Fact]
    public async Task ThePersonSeesOneContinuousStream_TheTextOfBothCallsInOrder_WithNothingBetweenThem()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Cut("The projects are alp") : ScriptedModel.Text("ha and beta."));

        await RunAsync();

        _store.Kinds.ShouldBe([AssistantEventKinds.RunStarted, AssistantEventKinds.TextDelta, AssistantEventKinds.TextDelta, AssistantEventKinds.TurnCompleted]);
        string.Concat(_store.Events.Where(e => e.Kind == AssistantEventKinds.TextDelta).Select(e => JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty("text").GetString())).ShouldBe("The projects are alpha and beta.");
    }

    [Fact]
    public async Task TheRequestThatContinues_CarriesWhatWasSaidAndAUserMessageToGoOn_ButNeitherIsStoredAsTheConversation()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Cut("The projects are alp") : ScriptedModel.Text("ha and beta."));

        await RunAsync();

        var second = _model.Requests[1].Messages;

        second.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant, ModelRole.User]);
        second[1].Text.ShouldBe("The projects are alp");
        second[2].Text.ShouldBe(AssistantContinuation.Prompt);
        _model.Requests[0].Messages.Count.ShouldBe(1, "the first request has no continuation");
        _store.Messages.Select(m => m.Text).ShouldNotContain(AssistantContinuation.Prompt);
        _store.Messages.Count(m => m.Role == ModelRole.User).ShouldBe(1, "nothing the person did not write is stored as theirs");
    }

    [Fact]
    public async Task ManyCutOffs_EachAddingText_AreOneAnswer()
    {
        _model = new ScriptedModel((n, _) => n <= 3 ? Cut($"part{n} ") : ScriptedModel.Text("end"));

        await RunAsync();

        _store.Messages.Last().Text.ShouldBe("part1 part2 part3 end");
        _model.Requests[3].Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant, ModelRole.User]);
        _model.Requests[3].Messages[1].Text.ShouldBe("part1 part2 part3 ");
    }

    [Fact]
    public async Task TwoCutOffsInARowThatAddNoText_EndTheRunWithTheLimitError_AndTheTextSoFarIsSaved()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Cut("The projects are alp") : Cut(string.Empty));

        await RunAsync();

        _model.Requests.Count.ShouldBe(3, "one cut-off with text, then two that add none");
        _store.Messages.Last().Text.ShouldBe("The projects are alp");
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.LimitReached);
        _store.Outcome.ErrorMessage.ShouldContain("50 output tokens");
    }

    [Fact]
    public async Task ACutOffThatAddsNoText_ButIsNotFollowedByAnother_IsNotTheEnd()
    {
        _model = new ScriptedModel((n, _) => n switch { 1 => Cut(string.Empty), 2 => Cut("some"), 3 => Cut(string.Empty), _ => ScriptedModel.Text(" more") });

        await RunAsync();

        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
        _store.Messages.Last().Text.ShouldBe("some more");
    }

    [Fact]
    public async Task AToolCallCutOffMidway_IsNeverRun_TheModelIsAskedAgain_AndOnlyTheCompleteCallRuns()
    {
        var cutCall = new ModelToolCall("c1", "squid_call_read", "{\"a\":");

        _model = new ScriptedModel((n, _) => n switch
        {
            1 => [new ModelTextDelta("Let me look. "), new ModelFinished(ModelMessage.FromAssistant("Let me look. ", [cutCall]), ModelStopReason.MaxTokens, new ModelUsage(10, 5))],
            2 => ScriptedModel.ToolCalls(null, new ModelToolCall("c2", "squid_call_read", "{}")),
            _ => ScriptedModel.Text("alpha and beta")
        });

        await RunAsync();

        _tools.Calls.Select(c => c.ArgumentsJson).ShouldBe(["{}"], "the cut-off call was never executed");
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
        _store.Messages.Where(m => m.Role == ModelRole.Assistant).First().Text.ShouldBe("Let me look. ");
        _store.Messages.SelectMany(m => m.ToolCalls).Select(c => c.Id).ShouldBe(["c2"]);
    }

    [Fact]
    public async Task ACutOffThatKeepsAddingText_IsBoundedByTheStepLimit_WithTheTextSaved()
    {
        Configure(new AssistantModelOptions { MaxOutputTokens = 50, MaxSteps = 3 });
        _model = new ScriptedModel((n, _) => Cut($"p{n} "));

        await RunAsync();

        _model.Requests.Count.ShouldBe(3);
        _store.Messages.Last().Text.ShouldBe("p1 p2 p3 ");
        _store.Outcome.ErrorMessage.ShouldContain("3 model calls");
    }

    [Fact]
    public async Task ACallThatFailsAfterTextShownInAContinuedAnswer_ShowsTheEarlierPartsAgain_SoDroppingTheTurnLosesNothing()
    {
        _model = new ScriptedModel((n, _) => n switch
        {
            1 => ScriptedModel.Text("part one. ", ModelStopReason.MaxTokens),
            2 => Fail(new ModelConnectionLostException("reset"), textFirst: "part t"),
            _ => ScriptedModel.Text("part two.")
        });

        await RunAsync();

        var shown = _store.Events.Where(e => e.Kind is AssistantEventKinds.TextDelta or AssistantEventKinds.RunResumed).ToList();

        shown.Select(e => e.Kind == AssistantEventKinds.RunResumed ? "|" : JsonDocument.Parse(e.PayloadJson).RootElement.GetProperty("text").GetString()).ShouldBe(["part one. ", "part t", "|", "part one. ", "part two."], "after the turn is dropped, what was carried is shown again");
        _store.Messages.Last().Text.ShouldBe("part one. part two.");
    }

    private static ModelProviderState State(string data) => new("scripted", "m", data);

    private static IEnumerable<ModelStreamEvent> Finish(ModelMessage message, ModelStopReason stop)
    {
        foreach (var call in message.ToolCalls) yield return new ModelToolCallCompleted(call);

        yield return new ModelFinished(message, stop, new ModelUsage(10, 5));
    }

    [Fact]
    public async Task TheRequestThatContinues_CarriesTheProviderStateOfTheLatestCutOffCall_SoAModelThatThinksDoesNotRefuseIt()
    {
        _model = new ScriptedModel((n, _) => n switch
        {
            1 => Finish(ModelMessage.FromAssistant("one ", null, State("S1")), ModelStopReason.MaxTokens),
            2 => Finish(ModelMessage.FromAssistant("two ", null, State("S2")), ModelStopReason.MaxTokens),
            _ => ScriptedModel.Text("end")
        });

        await RunAsync();

        _model.Requests[1].Messages[1].ProviderState.ShouldBe(State("S1"));
        _model.Requests[2].Messages[1].Text.ShouldBe("one two ");
        _model.Requests[2].Messages[1].ProviderState.ShouldBe(State("S2"), "the latest call's: what a model that thinks needs back is what it last produced");
    }

    [Fact]
    public async Task TheSavedMessage_HoldsTheProviderStateOfTheCallThatFinishedTheAnswer_NotAMixOfSeveral()
    {
        var call = new ModelToolCall("c1", "squid_call_read", "{}");

        _model = new ScriptedModel((n, _) => n switch
        {
            1 => Finish(ModelMessage.FromAssistant("part ", null, State("S1")), ModelStopReason.MaxTokens),
            2 => Finish(ModelMessage.FromAssistant("two", [call], State("S2")), ModelStopReason.ToolUse),
            _ => ScriptedModel.Text("done")
        });

        await RunAsync();

        var saved = _store.Messages.First(m => m.Role == ModelRole.Assistant);

        saved.Text.ShouldBe("part two");
        saved.ToolCalls.Single().Id.ShouldBe("c1");
        saved.ProviderState.ShouldBe(State("S2"), "the tool call it made is sent back with the thinking that produced it; the first call's thinking belongs to text that was cut off");
    }

    [Fact]
    public async Task ACutOffThatEndsInAnAnswerWithNoState_SavesNoState_WhateverTheCutOffCarried()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Finish(ModelMessage.FromAssistant("part ", null, State("S1")), ModelStopReason.MaxTokens) : ScriptedModel.Text("end"));

        await RunAsync();

        _store.Messages.Last().ProviderState.ShouldBeNull();
    }

    private static IEnumerable<ModelStreamEvent> Fail(Exception failure, string textFirst = null)
    {
        if (textFirst != null) yield return new ModelTextDelta(textFirst);

        throw failure;
    }
}
