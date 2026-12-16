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

/// <summary>A model call that fails for what a moment later may fix is tried again inside its turn, up to five times, and a run says so: the events, the waits, what is never executed twice, and how cancelling ends a backoff.</summary>
public class AssistantRunRetryTests
{
    private readonly InMemoryRunStore _store = new();
    private readonly FakeAssistantModelDataProvider _settings = new();
    private readonly RunGateKit _gate;
    private readonly Mock<IPlanApprovals> _approvals = new();
    private readonly ImmediateRetryPacing _pacing = new();
    private readonly ScriptedToolExecutor _tools = new(_ => new AssistantToolResult("projects: alpha, beta", false, null));
    private readonly ClaimedRun _claim = new(Guid.NewGuid(), Guid.NewGuid(), 1, AssistantRunStatus.Running);

    private ScriptedModel _model;

    public AssistantRunRetryTests()
    {
        _store.Messages.Add(ModelMessage.FromUser("what projects exist"));
        _gate = new RunGateKit(_settings);
        _settings.SaveAsync(new AssistantModelSettings { Enabled = true, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(new AssistantModelOptions()) }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task RunAsync()
    {
        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);

        await new AssistantRunExecution(_store, _settings, new ModelClientRegistry([_model]), _tools, catalog, space.Object, _gate.Gate, _approvals.Object, _pacing, new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake()).RunAsync(_claim, CancellationToken.None);
    }

    private static IEnumerable<ModelStreamEvent> Fail(Exception failure, string textFirst = null)
    {
        if (textFirst != null) yield return new ModelTextDelta(textFirst);

        throw failure;
    }

    private static JsonElement Payload(RunEvent ev) => JsonDocument.Parse(ev.PayloadJson).RootElement;

    [Fact]
    public async Task AServerThatFailsTwiceAndThenAnswers_CompletesTheRun_WithOneRetryEventPerRetry_AndTheWaitsOfTheBackoff()
    {
        _model = new ScriptedModel((n, _) => n <= 2 ? Fail(new ModelServerErrorException(503)) : ScriptedModel.Text("alpha and beta"));

        await RunAsync();

        _model.Requests.Count.ShouldBe(3);
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
        _store.Messages.Select(m => m.Text).ShouldBe(["what projects exist", "alpha and beta"]);

        var retries = _store.Events.Where(e => e.Kind == AssistantEventKinds.ModelRetrying).ToList();

        retries.Select(r => r.PayloadJson).ShouldBe(["{\"attempt\":1,\"maxAttempts\":5,\"waitSeconds\":1,\"reason\":\"server_error\"}", "{\"attempt\":2,\"maxAttempts\":5,\"waitSeconds\":2,\"reason\":\"server_error\"}"]);
        _pacing.Waits.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);
        _store.Kinds.ShouldNotContain(AssistantEventKinds.RunResumed, "no text was shown, so there is nothing for a client to drop");
    }

    [Fact]
    public async Task AFailureThatNeverStops_IsRetriedFiveTimes_ThenEndsTheRunWithItsOwnKind()
    {
        _model = new ScriptedModel((_, _) => Fail(new ModelRateLimitedException()));

        await RunAsync();

        _model.Requests.Count.ShouldBe(6, "the first call and five retries");
        _store.Kinds.Count(k => k == AssistantEventKinds.ModelRetrying).ShouldBe(5);
        _pacing.Waits.Select(w => w.TotalSeconds).ShouldBe([1, 2, 4, 8, 16]);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.ModelRateLimited);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(413)]
    [InlineData(422)]
    public async Task ARequestTheProviderRefuses_IsNotRetried(int status)
    {
        _model = new ScriptedModel((_, _) => Fail(new ModelResponseInvalidException($"HTTP {status}", status)));

        await RunAsync();

        _model.Requests.Count.ShouldBe(1);
        _store.Kinds.ShouldNotContain(AssistantEventKinds.ModelRetrying);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.ModelInvalidResponse);
    }

    [Fact]
    public async Task ARefusedKey_IsNotRetried()
    {
        _model = new ScriptedModel((_, _) => Fail(new ModelUnauthorizedException(401)));

        await RunAsync();

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.ModelUnauthorized);
    }

    [Fact]
    public async Task ARetryAfterTheProviderSent_SetsTheWait_AndIsWhatTheEventSays()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Fail(new ModelRateLimitedException { RetryAdvice = new ModelRetryAdvice(TimeSpan.FromSeconds(12), null) }) : ScriptedModel.Text("ok"));

        await RunAsync();

        _pacing.Waits.ShouldBe([TimeSpan.FromSeconds(12)]);
        Payload(_store.Events.Single(e => e.Kind == AssistantEventKinds.ModelRetrying)).GetProperty("waitSeconds").GetDouble().ShouldBe(12);
    }

    [Fact]
    public async Task AStreamThatEndsWithoutAFinalEvent_IsRetried_WithItsOwnReason()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? [new ModelTextDelta("par")] : ScriptedModel.Text("complete"));

        await RunAsync();

        _model.Requests.Count.ShouldBe(2);
        Payload(_store.Events.Single(e => e.Kind == AssistantEventKinds.ModelRetrying)).GetProperty("reason").GetString().ShouldBe("stream_ended_early");
        _store.Messages.Last().Text.ShouldBe("complete");
    }

    [Fact]
    public async Task TextAlreadyShown_WhenTheCallFails_IsFollowedByRunResumed_SoAClientThatKnowsNothingOfRetryingDropsIt_AndTheAnswerIsSavedOnce()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? Fail(new ModelConnectionLostException("reset"), textFirst: "The proj") : ScriptedModel.Text("The projects are alpha."));

        await RunAsync();

        _store.Kinds.ShouldBe([AssistantEventKinds.RunStarted, AssistantEventKinds.TextDelta, AssistantEventKinds.ModelRetrying, AssistantEventKinds.RunResumed, AssistantEventKinds.TextDelta, AssistantEventKinds.TurnCompleted]);
        Payload(_store.Events.Single(e => e.Kind == AssistantEventKinds.RunResumed)).GetProperty("attempt").GetInt32().ShouldBe(1);
        _store.Messages.Where(m => m.Role == ModelRole.Assistant).Select(m => m.Text).ShouldBe(["The projects are alpha."]);
    }

    [Fact]
    public async Task ACallThatFailsAfterItsToolCallsStreamed_ExecutesNothingTwice_TheToolsRunOnceFromTheAnswerThatCompleted()
    {
        _model = new ScriptedModel((n, _) => n switch
        {
            1 => ToolCallThenLose(),
            2 => ScriptedModel.ToolCalls(null, new ModelToolCall("c1", "squid_call_read", "{}")),
            _ => ScriptedModel.Text("done")
        });

        await RunAsync();

        _tools.Calls.Count.ShouldBe(1, "the failed stream's tool call was never executed, and the retried one was executed once");
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
    }

    private static IEnumerable<ModelStreamEvent> ToolCallThenLose()
    {
        yield return new ModelToolCallCompleted(new ModelToolCall("c0", "squid_call_read", "{}"));

        throw new ModelConnectionLostException("reset");
    }

    [Fact]
    public async Task Cancelling_DuringABackoff_EndsTheRunAtOnce_WithoutAnotherCall()
    {
        _model = new ScriptedModel((_, _) => Fail(new ModelServerErrorException(503)));
        _pacing.DuringWait = async ct =>
        {
            _store.Renewal = AssistantRunStatus.Cancelling;

            await Task.Delay(Timeout.Infinite, ct);
        };

        await RunAsync();

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Cancelled));
    }
}
