using System.IO;
using System.Linq;
using System.Text.Json;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>The run pipeline over an in-memory store with the real store's fence, a scripted model and a scripted tool executor: what is written, in what order, and what ends the run how.</summary>
public class AssistantRunExecutionTests
{
    private readonly InMemoryRunStore _store = new();
    private readonly FakeAssistantModelDataProvider _settings = new();
    private readonly RunGateKit _gate;
    private readonly Mock<IPlanApprovals> _approvals = new();
    private readonly ImmediateRetryPacing _pacing = new();
    private readonly ScriptedToolExecutor _tools;
    private readonly ClaimedRun _claim = new(Guid.NewGuid(), Guid.NewGuid(), 1, AssistantRunStatus.Running);

    private ScriptedModel _model;
    private AssistantToolResult _toolAnswer = new("projects: alpha, beta", false, null);
    private Exception _toolFailure;

    public AssistantRunExecutionTests()
    {
        _store.Messages.Add(ModelMessage.FromUser("what projects exist"));
        _tools = new ScriptedToolExecutor(_ => _toolFailure != null ? throw _toolFailure : _toolAnswer);
        _gate = new RunGateKit(_settings);

        Configure(new AssistantModelOptions());
    }

    private void Configure(AssistantModelOptions options, bool enabled = true) => _settings.SaveAsync(new AssistantModelSettings { Enabled = enabled, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(options) }, CancellationToken.None).GetAwaiter().GetResult();

    private static McpToolCatalog Catalog() => new(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);

    private async Task RunAsync(CancellationToken workerToken = default, ClaimedRun claim = null)
    {
        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        var execution = new AssistantRunExecution(_store, _settings, new ModelClientRegistry([_model]), _tools, Catalog(), space.Object, _gate.Gate, _approvals.Object, _pacing, new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake());

        await execution.RunAsync(claim ?? _claim, workerToken);
    }

    private static ModelToolCall Call(string id = "c1", string args = "{}") => new(id, "squid_call_read", args);

    [Fact]
    public async Task AnAnswerWithoutTools_StreamsTheText_SavesOneMessage_AndFinishesCompletedWithItsCost()
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("There are two projects."));

        await RunAsync();

        _store.Kinds.ShouldBe([AssistantEventKinds.RunStarted, AssistantEventKinds.TextDelta, AssistantEventKinds.TurnCompleted]);
        _store.Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant]);
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
        _store.Usage.ShouldBe(new ModelUsage(10, 5));
        JsonDocument.Parse(_store.Events[1].PayloadJson).RootElement.GetProperty("text").GetString().ShouldBe("There are two projects.");
    }

    [Fact]
    public async Task ARequest_CarriesTheSystemPromptWithTheSpaceName_TheAllowedTools_AndTheSettingsAnswerLimit()
    {
        Configure(new AssistantModelOptions { MaxOutputTokens = 777 });
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("ok"));

        await RunAsync();

        var request = _model.Requests.Single();

        request.SystemPrompt.ShouldContain("Payments");
        request.Tools.Select(t => t.Name).ShouldBe(["squid_call_read"]);
        request.MaxOutputTokens.ShouldBe(777);
        request.Messages.Single().Text.ShouldBe("what projects exist");
    }

    [Fact]
    public async Task AToolCall_RunsAsTheConversationsUserInItsSpace_ThenTheNextTurnSeesTheResult_AndTheTurnIsSavedAllAtOnce()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls("Let me look.", Call(args: "{\"spaceId\":99}")) : ScriptedModel.Text("alpha and beta"));

        await RunAsync();

        _tools.Calls.Single().ShouldBe(new AssistantToolCall(42, 7, "squid_call_read", "{\"spaceId\":99}") { RunId = _claim.RunId });
        _store.Kinds.ShouldBe([AssistantEventKinds.RunStarted, AssistantEventKinds.TextDelta, AssistantEventKinds.ToolStarted, AssistantEventKinds.ToolFinished, AssistantEventKinds.TurnCompleted, AssistantEventKinds.TextDelta, AssistantEventKinds.TurnCompleted]);
        _store.Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant, ModelRole.ToolResult, ModelRole.Assistant]);
        _store.Turns.ShouldBe(2);
        _model.Requests[1].Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant, ModelRole.ToolResult]);
        _model.Requests[1].Messages[2].Text.ShouldBe("projects: alpha, beta");
        _model.Requests[1].Messages[2].ToolCallId.ShouldBe("c1");
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
    }

    [Fact]
    public async Task ToolStartedAndFinished_CarryTheNameWhetherItFailedAndATruncatedPreview()
    {
        _toolAnswer = new AssistantToolResult(new string('p', 5000), true, null);
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Call()) : ScriptedModel.Text("done"));

        await RunAsync();

        var started = JsonDocument.Parse(_store.Events.Single(e => e.Kind == AssistantEventKinds.ToolStarted).PayloadJson).RootElement;
        var finished = JsonDocument.Parse(_store.Events.Single(e => e.Kind == AssistantEventKinds.ToolFinished).PayloadJson).RootElement;

        started.GetProperty("name").GetString().ShouldBe("squid_call_read");
        finished.GetProperty("isError").GetBoolean().ShouldBeTrue();
        finished.GetProperty("preview").GetString().Length.ShouldBeLessThanOrEqualTo(AssistantToolResultLimits.PreviewChars + 1);
    }

    [Fact]
    public async Task ACallThatWaitsForATask_SaysWhichWhenItStarts()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, new ModelToolCall("c1", "squid_wait_task", "{\"taskId\":42}")) : ScriptedModel.Text("done"));

        await RunAsync();

        JsonDocument.Parse(_store.Events.Single(e => e.Kind == AssistantEventKinds.ToolStarted).PayloadJson).RootElement.GetProperty("taskId").GetInt32().ShouldBe(42);
    }

    [Fact]
    public async Task ABigToolResult_IsCappedBeforeItIsSavedOrSentToTheModel()
    {
        _toolAnswer = new AssistantToolResult(new string('r', 50_000), false, null);
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Call()) : ScriptedModel.Text("done"));

        await RunAsync();

        var saved = _store.Messages.Single(m => m.Role == ModelRole.ToolResult).Text;

        saved.Length.ShouldBeLessThan(AssistantToolResultLimits.MaxResultChars + 300);
        saved.ShouldContain("truncated");
        _model.Requests[1].Messages.Last().Text.ShouldBe(saved);
    }

    [Fact]
    public async Task AModelThatFailsMidTurn_SavesNoMessageOfThatTurn_AndFailsTheRun()
    {
        _model = new ScriptedModel((_, _) => ThrowAfterText());

        await RunAsync();

        _store.Messages.Count.ShouldBe(1, "only the user's message: a turn's messages are saved when it completes");
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Failed);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.ModelUnreachable);
    }

    private static IEnumerable<ModelStreamEvent> ThrowAfterText()
    {
        yield return new ModelTextDelta("partial");

        throw new ModelUnreachableException("connection reset");
    }

    public static IEnumerable<object[]> ModelFailures() =>
    [
        [new ModelUnauthorizedException(401), AssistantRunErrorKind.ModelUnauthorized],
        [new ModelRateLimitedException(), AssistantRunErrorKind.ModelRateLimited],
        [new ModelResponseInvalidException("garbage"), AssistantRunErrorKind.ModelInvalidResponse],
        [new InvalidOperationException("boom"), AssistantRunErrorKind.Internal]
    ];

    [Theory]
    [MemberData(nameof(ModelFailures))]
    public async Task AFailedModelCall_FailsTheRunWithASafeKindAndSentence(Exception failure, AssistantRunErrorKind kind)
    {
        _model = new ScriptedModel((_, _) => throw failure);

        await RunAsync();

        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Failed);
        _store.Outcome.ErrorKind.ShouldBe(kind);
        _store.Outcome.ErrorMessage.ShouldNotContain(failure.Message, Case.Insensitive);
    }

    [Fact]
    public async Task TheTurnLimit_EndsTheRun_AfterThatManyTurns()
    {
        Configure(new AssistantModelOptions { MaxSteps = 3 });
        _model = new ScriptedModel((n, _) => ScriptedModel.ToolCalls(null, Call($"c{n}")));

        await RunAsync();

        _model.Requests.Count.ShouldBe(3);
        _store.Turns.ShouldBe(3);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.LimitReached);
        _store.Outcome.ErrorMessage.ShouldContain("3 model calls");
    }

    [Fact]
    public async Task AnAnswerCutOffByTheOutputLimit_ThatTheModelCannotContinue_IsSavedAsFarAsItWent_AndFailsTheRunAsLimitReached()
    {
        Configure(new AssistantModelOptions { MaxOutputTokens = 777 });
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.Text("The projects are alp", ModelStopReason.MaxTokens) : ScriptedModel.Text(string.Empty, ModelStopReason.MaxTokens));

        await RunAsync();

        _store.Messages.Last().Text.ShouldBe("The projects are alp");
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.LimitReached);
        _store.Outcome.ErrorMessage.ShouldContain("777 output tokens");
    }

    [Fact]
    public async Task TheDurationLimit_StopsAModelThatNeverAnswers_AndFailsTheRunAsLimitReached()
    {
        _gate.Status.LimitsOverride = AssistantModelOptionCatalog.Resolve(null) with { MaxRunDuration = TimeSpan.FromSeconds(1) };
        _model = new ScriptedModel((_, _) => Endless());

        await RunAsync();

        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Failed);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.LimitReached);
        _store.Outcome.ErrorMessage.ShouldContain("0.02 minutes");
    }

    private static IEnumerable<ModelStreamEvent> Endless()
    {
        while (true) yield return new ModelTextDelta(".");
    }

    [Fact]
    public async Task AToolTheModelMayNotRun_EndsTheRunAsToolRefused()
    {
        _toolFailure = new AssistantToolNotAllowedException("squid_apply_plan");
        _model = new ScriptedModel((_, _) => ScriptedModel.ToolCalls(null, new ModelToolCall("c1", "squid_apply_plan", "{}")));

        await RunAsync();

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.ToolRefused);
        _store.Messages.Count.ShouldBe(1, "the refused turn is not saved");
    }

    [Fact]
    public async Task AToolTheModelMadeUp_IsAnErrorTheModelIsToldAbout_NotTheEndOfTheRun()
    {
        _toolFailure = new AssistantToolUnknownException("squid_made_up");
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, new ModelToolCall("c1", "squid_made_up", "{}")) : ScriptedModel.Text("sorry"));

        await RunAsync();

        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
        _model.Requests[1].Messages.Last().IsError.ShouldBeTrue();
        _model.Requests[1].Messages.Last().Text.ShouldContain("squid_made_up");
    }

    [Fact]
    public async Task ARunThatIsAlreadyCancelling_EndsCancelled_WithoutCallingTheModel()
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("never"));

        await RunAsync(claim: _claim with { Status = AssistantRunStatus.Cancelling });

        _model.Requests.ShouldBeEmpty();
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Cancelled));
    }

    [Fact]
    public async Task ARunTakenOver_AnnouncesItself_AsResumedWithItsAttempt()
    {
        _store.HeldAttempt = 2;
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("ok"));

        await RunAsync(claim: _claim with { Attempt = 2 });

        _store.Kinds.First().ShouldBe(AssistantEventKinds.RunResumed);
        JsonDocument.Parse(_store.Events[0].PayloadJson).RootElement.GetProperty("attempt").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task AWorkerThatLostTheRunMidTurn_WritesNothingMore_NotTheTurnNotTheEnd()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Call()) : ScriptedModel.Text("never reached"));
        _store.BeforeEventWrite = count => { if (count == 2) _store.HeldAttempt = 2; };

        await RunAsync();

        _store.Messages.Count.ShouldBe(1, "the stale worker saved no message");
        _store.Outcome.ShouldBeNull("the stale worker did not end the run: the new holder does");
        _store.Kinds.Count.ShouldBe(2);
        _model.Requests.Count.ShouldBe(1, "and it stopped asking the model");
    }

    public static IEnumerable<object[]> ShortDatabaseFailures() =>
    [
        [new Npgsql.NpgsqlException("the connection broke", new IOException("reset by peer"))],
        [new TimeoutException("the command timed out")],
        [new InvalidOperationException("wrapped", new Npgsql.NpgsqlException("the connection broke", new IOException("reset by peer")))]
    ];

    [Theory]
    [MemberData(nameof(ShortDatabaseFailures))]
    public async Task AShortDatabaseFailure_WritingAnEvent_DoesNotEndTheRun_ItsLeaseRunsOutAndAnotherWorkerTakesItOver(Exception failure)
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("an answer"));
        _store.BeforeEventWrite = count => { if (count == 1) throw failure; };

        await RunAsync();

        _store.Outcome.ShouldBeNull("the run is not failed as Internal: it continues elsewhere");
        _store.Ended.ShouldBeFalse();
        _store.Released.ShouldBeEmpty("nothing is written to a database that just failed; the lease runs out, and the takeover counts toward its bound");
    }

    [Fact]
    public async Task AShortDatabaseFailure_SavingATurn_DoesNotEndTheRun_Either()
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("an answer"));
        _store.BeforeTurnWrite = () => throw new Npgsql.NpgsqlException("the connection broke", new IOException("reset by peer"));

        await RunAsync();

        _store.Outcome.ShouldBeNull();
        _store.Messages.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ADatabaseFailureThatIsNotShort_StillEndsTheRunAsInternal()
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("an answer"));
        _store.BeforeEventWrite = count => { if (count == 1) throw new InvalidOperationException("a constraint failed"); };

        await RunAsync();

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.Internal);
    }

    [Fact]
    public async Task AWorkerThatIsShuttingDown_WritesNothingButReleasesItsLease_SoTheRunIsTakenOverAtOnce()
    {
        using var stopping = new CancellationTokenSource();

        _model = new ScriptedModel((_, _) => StopThenText(stopping));

        await RunAsync(stopping.Token);

        _store.Outcome.ShouldBeNull();
        _store.Released.ShouldBe([1], "its lease is let go at once, so another replica need not wait for it to run out");
        _store.Messages.Count.ShouldBe(1);
        _store.Kinds.ShouldNotContain(AssistantEventKinds.RunFinished);
    }

    private static IEnumerable<ModelStreamEvent> StopThenText(CancellationTokenSource stopping)
    {
        stopping.Cancel();

        yield return new ModelTextDelta("x");
    }

    [Fact]
    public async Task TheAssistantSwitchedOffBetweenTheMessageAndTheRun_FailsTheRunAsDisabled()
    {
        Configure(new AssistantModelOptions(), enabled: false);
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("never"));

        await RunAsync();

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Failed);
        _store.Outcome.ErrorMessage.ShouldContain("switched off");
        _model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAssistantWithNoSettingsRowAtAll_FailsTheRunAsDisabled_Too()
    {
        var execution = new AssistantRunExecution(_store, new FakeAssistantModelDataProvider(), new ModelClientRegistry([new ScriptedModel((_, _) => ScriptedModel.Text("never"))]), _tools, Catalog(), new Mock<ISpaceDataProvider>().Object, _gate.Gate, _approvals.Object, _pacing, new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake());

        await execution.RunAsync(_claim, CancellationToken.None);

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
    }

    [Fact]
    public async Task ASpaceThatDisablesAiAgentsBetweenTheMessageAndTheRun_FailsTheRunAsDisabled_BeforeAnyTool()
    {
        _gate.Policies.Setup(p => p.GetAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { AgentAccess = AgentAccess.Disabled });
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("never"));

        await RunAsync();

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _tools.Calls.ShouldBeEmpty();
    }

    // ── A run with no time limit asks again before every model call ─────────

    // The first model call asks for a tool; while that tool runs, `change` happens. The second call must not be made when `change` takes the run's right to go on.
    private async Task RunWhere(Action change)
    {
        _tools.OnCall = change;
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Call()) : ScriptedModel.Text("never reached"));

        await RunAsync();
    }

    [Fact]
    public async Task TheAssistantSwitchedOffWhileARunWorks_EndsItBeforeTheNextModelCall()
    {
        await RunWhere(() => _settings.Row.Enabled = false);

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _store.Outcome.ErrorMessage.ShouldContain("switched off");
    }

    [Fact]
    public async Task TheUserDisabledWhileARunWorks_EndsItBeforeTheNextModelCall()
    {
        await RunWhere(() => _gate.Principals.Setup(p => p.BuildAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new AssistantUserDisabledException(42)));

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _store.Outcome.ErrorMessage.ShouldContain("no longer an active user");
    }

    [Fact]
    public async Task TheUserRemovedFromTheSpaceWhileARunWorks_EndsItBeforeTheNextModelCall()
    {
        await RunWhere(() => _gate.Membership.Setup(m => m.IsMemberAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false));

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _store.Outcome.ErrorMessage.ShouldContain("no longer a member");
    }

    [Fact]
    public async Task TheSpaceDisablingAgentsWhileARunWorks_EndsItBeforeTheNextModelCall()
    {
        await RunWhere(() => _gate.Policies.Setup(p => p.GetAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { AgentAccess = AgentAccess.Disabled }));

        _model.Requests.Count.ShouldBe(1);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _store.Outcome.ErrorMessage.ShouldContain("disabled in this space");
    }

    [Fact]
    public async Task AChangedLimit_ReachesARunInFlight_AtItsNextModelCall()
    {
        _model = new ScriptedModel((n, _) => ScriptedModel.ToolCalls(null, Call($"c{n}")));
        _tools.OnCall = () => Configure(new AssistantModelOptions { MaxSteps = 2 });

        await RunAsync();

        _model.Requests.Count.ShouldBe(2, "the limit was lowered to 2 while the first call's tool ran");
        _store.Outcome.ErrorMessage.ShouldContain("2 model calls");
    }

    [Fact]
    public async Task ALongRun_ReadsTheSettingsWithTheKeyOnce_AndTheKeylessStatusBeforeEveryCall()
    {
        _model = new ScriptedModel((n, _) => n < 4 ? ScriptedModel.ToolCalls(null, Call($"c{n}")) : ScriptedModel.Text("done"));

        await RunAsync();

        _model.Requests.Count.ShouldBe(4);
        _settings.Reads.ShouldBe(1, "decrypting the key runs PBKDF2 with 600,000 iterations: once per run");
        _gate.Status.Reads.ShouldBe(5, "once before the run starts and once before each of the four model calls");
    }

    [Fact]
    public void TheGate_DoesNotDependOnTheDecryptingSettingsProvider()
    {
        typeof(AssistantRunGate).GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ShouldNotContain(typeof(IAssistantModelDataProvider));
    }

    [Fact]
    public async Task ARunWithNoTimeLimit_IsNotCutOffByASilentModel()
    {
        _model = new ScriptedModel((_, _) => SilentThenText());

        await RunAsync();

        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
    }

    private static IEnumerable<ModelStreamEvent> SilentThenText()
    {
        Thread.Sleep(1500);

        return ScriptedModel.Text("answered after a long silence");
    }

    [Fact]
    public async Task TheConnectionToTheModel_CarriesTheExtraFieldsAndOutputLimit_AndNoRequestTimeout()
    {
        Configure(new AssistantModelOptions { MaxOutputTokens = 900, ExtraRequestFields = System.Text.Json.JsonDocument.Parse("{\"reasoning_effort\":\"low\"}").RootElement.Clone() });
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("ok"));

        await RunAsync();

        _model.Connections.Single().RequestTimeout.ShouldBeNull("a run has no time limit unless the settings set one, and then it is the run's");
        _model.Connections.Single().ExtraRequestFields["reasoning_effort"].GetValue<string>().ShouldBe("low");
        _model.Connections.Single().MaxOutputTokens.ShouldBe(900);
    }

    [Fact]
    public async Task ALongConversation_IsTrimmedInTheRequest_ButNothingSavedIsChanged()
    {
        Configure(new AssistantModelOptions { ContextWindowTokens = 8_000 });

        var budget = AssistantConversationTrimmer.BudgetTokensFor(AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 8_000 }), AssistantConversationTrimmer.EstimateTokens(AssistantSystemPrompt.For("Payments")) + 40);

        for (var i = 0; i < 6; i++)
        {
            _store.Messages.AddRange([ModelMessage.FromAssistant($"old answer {i}"), ModelMessage.FromUser($"old question {i}")]);
            _store.Messages.AddRange([ModelMessage.FromAssistant(null, [new ModelToolCall($"o{i}", "squid_call_read", "{}")]), ModelMessage.FromToolResult($"o{i}", new string('z', budget))]);
        }

        _store.Messages.Add(ModelMessage.FromUser("latest question"));

        var savedBefore = _store.Messages.Select(m => m.Text).ToList();

        _model = new ScriptedModel((_, _) => ScriptedModel.Text("ok"));

        await RunAsync();

        AssistantConversationTrimmer.Size(_model.Requests.Single().Messages).ShouldBeLessThanOrEqualTo(budget + 200);
        _model.Requests.Single().Messages.Last().Text.ShouldBe("latest question");
        _store.Messages.Take(savedBefore.Count).Select(m => m.Text).ShouldBe(savedBefore);
    }

    [Fact]
    public async Task AnEmptyAnswer_IsNotSaved_TheRunStillFinishesCompleted_AndItsCostIsKept()
    {
        _model = new ScriptedModel((_, _) => [new ModelFinished(ModelMessage.FromAssistant(null), ModelStopReason.EndTurn, new ModelUsage(10, 0))]);

        await RunAsync();

        _store.Messages.Select(m => m.Role).ShouldBe([ModelRole.User], "an assistant message with no text and no tool calls would make every later request fail");
        _store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));
        _store.Usage.ShouldBe(new ModelUsage(10, 0));
        _store.Turns.ShouldBe(1);
    }

    [Fact]
    public async Task AnEmptyTurnAfterToolCalls_SavesTheCallsAndTheirResults_ButNotTheEmptyAnswer()
    {
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Call()) : [new ModelFinished(ModelMessage.FromAssistant(""), ModelStopReason.EndTurn, new ModelUsage(1, 0))]);

        await RunAsync();

        _store.Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant, ModelRole.ToolResult]);
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
    }
}
