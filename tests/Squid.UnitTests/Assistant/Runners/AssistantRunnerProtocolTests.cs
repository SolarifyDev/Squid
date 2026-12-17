using System.Linq;
using System.Text;
using Squid.Api.Assistant.Runners;
using Squid.Api.Assistant.Runs;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Enums.Assistant;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Models.Plans;
using Squid.UnitTests.Assistant.Runs;

namespace Squid.UnitTests.Assistant.Runners;

/// <summary>
/// The server's side of the runner protocol, over mocks of the stores: what is handed to a runner (and that nothing is while "My computer" is off), what a runner may report (text, with its limits), and how the end of an attempt becomes stored messages, a pause for an
/// approval, a failure or a cancel: only from the server's own record of what the harness did, and only while this attempt holds this computer's run.
/// </summary>
public class AssistantRunnerProtocolTests
{
    private const int UserId = 42;
    private const string ApplyArguments = "{\"token\":\"t\",\"spaceId\":7}";

    private readonly Mock<IAssistantLocalRunStore> _local = new();
    private readonly Mock<IAssistantRunStore> _runs = new();
    private readonly Mock<IAssistantRunnerWake> _wake = new();
    private readonly Mock<Squid.Api.Assistant.Runs.IAssistantRunGate> _gate = new();
    private readonly Mock<IAssistantModelStatusReader> _status = new();
    private readonly Mock<ISpaceDataProvider> _spaces = new();
    private readonly Mock<IPlanApprovals> _approvals = new();

    private readonly AssistantRunnerIdentity _runner = new(Guid.NewGuid(), UserId, "Mars's MacBook");
    private readonly Guid _runId = Guid.NewGuid();
    private readonly Guid _conversationId = Guid.NewGuid();

    public AssistantRunnerProtocolTests()
    {
        _status.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(false, AssistantModelOptionCatalog.Resolve(null), false));
        _spaces.Setup(s => s.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });
        _runs.Setup(r => r.AppendEventsAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<RunEvent>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _runs.Setup(r => r.FinishAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunOutcome>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _runs.Setup(r => r.CompleteAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunCompletion>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _runs.Setup(r => r.PauseAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunPause>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _runs.Setup(r => r.LoadMessagesAsync(_conversationId, It.IsAny<CancellationToken>())).ReturnsAsync([ModelMessage.FromUser("first"), ModelMessage.FromAssistant("answer"), ModelMessage.FromUser("Deploy Web Shop 1.0.0 to Development")]);
    }

    private AssistantRunnerProtocolService Protocol() => new(_local.Object, _runs.Object, _wake.Object, _gate.Object, _status.Object, _spaces.Object, _approvals.Object);

    private LocalClaim Claim(string kind = "message", string text = null) => new(_runId, _conversationId, 1, UserId, 7, "t", "antigravity", kind, text);

    private void Held(string status = "Running", int attempt = 1) => _local.Setup(l => l.FindRunAsync(_runId, _runner.RunnerId, It.IsAny<CancellationToken>())).ReturnsAsync(new LocalRunState(_runId, attempt, status, UserId, 7, _conversationId));

    // The harness spoke before it called its tools: every call comes after the text.
    private void Turn(string text, params LocalToolCall[] calls) => _local.Setup(l => l.LoadTurnAsync(_runId, 1, It.IsAny<CancellationToken>())).ReturnsAsync(new LocalTurn(text, calls.Select(c => c with { TextSeq = string.IsNullOrEmpty(text) ? 0 : 1 }).ToList()));

    private static RunnerFinishBody Finish(string outcome = "completed", int attempt = 1, string kind = null, string message = null) => new() { Attempt = attempt, Outcome = outcome, Error = kind == null && message == null ? null : new RunnerErrorDto { Kind = kind, Message = message }, Usage = new RunnerUsageDto { InputTokens = 120, OutputTokens = 45 }, HarnessVersion = "1.5.31", Model = "gemini" };

    // ── Work ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AClaimedRun_IsHandedOver_WithItsAttemptsToken_TheSpace_ThePrompt_AndWhatIsAsked()
    {
        string tokenHash = null;

        _local.Setup(l => l.ClaimAsync(_runner.RunnerId, It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback((Guid _, string hash, CancellationToken _) => tokenHash = hash).ReturnsAsync(Claim());

        var work = await Protocol().GetWorkAsync(_runner, 0, "https://squid.example.com/mcp", CancellationToken.None);
        var run = work.Run;

        run.Id.ShouldBe(_runId);
        run.Attempt.ShouldBe(1);
        run.ConversationId.ShouldBe(_conversationId);
        run.Harness.ShouldBe("antigravity");
        run.Space.ShouldBeEquivalentTo(new RunnerSpaceDto { Id = 7, Name = "Payments" });
        run.McpUrl.ShouldBe("https://squid.example.com/mcp");
        run.LeaseSeconds.ShouldBe(30);
        run.RunToken.ShouldStartWith("sqt_");
        tokenHash.ShouldBe(AssistantRunnerCredentials.Hash(run.RunToken), "only the hash was given to the store");
        run.SystemPrompt.ShouldContain("Payments");
        run.Input.Kind.ShouldBe("message");
        run.Input.Text.ShouldBe("Deploy Web Shop 1.0.0 to Development");
        run.History.Select(h => (h.Role, h.Text)).ShouldBe([("user", "first"), ("assistant", "answer")]);
        _runs.Verify(r => r.AppendEventsAsync(_runId, 1, It.Is<IReadOnlyList<RunEvent>>(e => e.Single().Kind == AssistantEventKinds.RunStarted), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARunTakenAgain_StartsWithRunResumed_NotRunStarted()
    {
        _local.Setup(l => l.ClaimAsync(_runner.RunnerId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Claim() with { Attempt = 3 });

        await Protocol().GetWorkAsync(_runner, 0, "u", CancellationToken.None);

        _runs.Verify(r => r.AppendEventsAsync(_runId, 3, It.Is<IReadOnlyList<RunEvent>>(e => e.Single().Kind == AssistantEventKinds.RunResumed), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NothingToDo_IsNoRun()
    {
        (await Protocol().GetWorkAsync(_runner, 0, "u", CancellationToken.None)).Run.ShouldBeNull();
    }

    [Fact]
    public async Task WithMyComputerSwitchedOff_NothingIsClaimed_ForAnyoneAsking()
    {
        _status.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(false, AssistantModelOptionCatalog.Resolve(null), false, false));
        _local.Setup(l => l.ClaimAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Claim());

        (await Protocol().GetWorkAsync(_runner, 0, "u", CancellationToken.None)).Run.ShouldBeNull();

        _local.Verify(l => l.ClaimAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(typeof(Squid.Api.Assistant.Runs.Exceptions.AssistantRunUnavailableException), AssistantRunErrorKind.AssistantDisabled)]
    [InlineData(typeof(Squid.Api.Assistant.Runs.Exceptions.AssistantRunRunnerRevokedException), AssistantRunErrorKind.RunnerRevoked)]
    public async Task ARunThatMayNoLongerWork_IsEndedWhereItWasClaimed_AndNotHandedOver(Type exception, AssistantRunErrorKind kind)
    {
        _local.Setup(l => l.ClaimAsync(_runner.RunnerId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Claim());
        _gate.Setup(g => g.EnsureLocalAllowedAsync(It.IsAny<RunOwner>(), It.IsAny<CancellationToken>())).ThrowsAsync((Exception)(exception == typeof(Squid.Api.Assistant.Runs.Exceptions.AssistantRunUnavailableException) ? new Squid.Api.Assistant.Runs.Exceptions.AssistantRunUnavailableException("the person left") : new Squid.Api.Assistant.Runs.Exceptions.AssistantRunRunnerRevokedException()));

        (await Protocol().GetWorkAsync(_runner, 0, "u", CancellationToken.None)).Run.ShouldBeNull();

        _runs.Verify(r => r.FinishAsync(_runId, 1, It.Is<RunOutcome>(o => o.Status == AssistantRunStatus.Failed && o.ErrorKind == kind), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARunWhoseStartCouldNotBeWritten_BecauseTheAttemptWasAlreadyLost_IsNotHandedOver()
    {
        _local.Setup(l => l.ClaimAsync(_runner.RunnerId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Claim());
        _runs.Setup(r => r.AppendEventsAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<RunEvent>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        (await Protocol().GetWorkAsync(_runner, 0, "u", CancellationToken.None)).Run.ShouldBeNull();
    }

    [Fact]
    public async Task AWaitingRequest_EndsQuietly_WhenTheServerIsStopping()
    {
        using var stopping = new CancellationTokenSource();

        _wake.Setup(w => w.WaitAsync(_runner.RunnerId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).Returns(async (Guid _, TimeSpan _, CancellationToken ct) => { await Task.Delay(Timeout.Infinite, ct); return false; });

        var waiting = Protocol().GetWorkAsync(_runner, 25, "u", stopping.Token);

        await Task.Delay(50);
        stopping.Cancel();

        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Run.ShouldBeNull();
    }

    [Fact]
    public async Task AWaitingRequest_LooksAgainWhenWoken_AndHandsOverTheRunThatCame()
    {
        var woken = false;

        _wake.Setup(w => w.WaitAsync(_runner.RunnerId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).Callback(() => woken = true).ReturnsAsync(true);
        _local.Setup(l => l.ClaimAsync(_runner.RunnerId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => woken ? Claim() : null);

        (await Protocol().GetWorkAsync(_runner, 25, "u", CancellationToken.None)).Run.Id.ShouldBe(_runId);
    }

    // ── Input and history ───────────────────────────────────────────────────

    [Fact]
    public void AnApprovalsInput_IsTheServersText_AndTheHistoryIsEverythingSaid()
    {
        var (input, history) = AssistantRunnerProtocolService.InputAndHistoryOf(Claim("approval", "The person approved plan p."), [ModelMessage.FromUser("ask"), ModelMessage.FromAssistant("Applying.", [new ModelToolCall("c", "t", "{}")]), ModelMessage.FromToolResult("c", "result"), ModelMessage.FromAssistant(null, [new ModelToolCall("d", "t", "{}")])]);

        input.Kind.ShouldBe("approval");
        input.Text.ShouldBe("The person approved plan p.");
        history.Select(h => h.Text).ShouldBe(["ask", "Applying."], "tool results and empty turns are not words");
    }

    [Fact]
    public void AMessagesInput_IsTheLastThingThePersonWrote_AndTheHistoryIsWhatCameBefore()
    {
        var (input, history) = AssistantRunnerProtocolService.InputAndHistoryOf(Claim(), [ModelMessage.FromUser("one"), ModelMessage.FromAssistant("two"), ModelMessage.FromUser("three")]);

        input.Text.ShouldBe("three");
        history.Select(h => h.Text).ShouldBe(["one", "two"]);
    }

    [Fact]
    public void TheHistory_DropsTheOldestFirst_ToStayWithinTwoHundredKilobytes()
    {
        var messages = Enumerable.Range(0, 30).Select(i => ModelMessage.FromUser(new string((char)('a' + i % 26), 10_000))).Append(ModelMessage.FromUser("now")).ToList();

        var (_, history) = AssistantRunnerProtocolService.InputAndHistoryOf(Claim(), messages);

        history.Sum(h => Encoding.UTF8.GetByteCount(h.Text)).ShouldBeLessThanOrEqualTo(AssistantRunnerLimits.MaxHistoryBytes);
        history.Count.ShouldBe(20);
        history.Last().Text.ShouldBe(messages[29].Text, "the newest is kept");
        history.First().Text.ShouldBe(messages[10].Text);
    }

    // ── Text ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AText_IsStoredWithItsSequence_AndAnswersTheRunsState()
    {
        _local.Setup(l => l.AppendTextAsync(_runId, _runner.RunnerId, 1, 4, "hello", It.IsAny<CancellationToken>())).ReturnsAsync(new TextAppended("Running", false));

        (await Protocol().AppendTextAsync(_runner, _runId, new RunnerTextBody { Attempt = 1, Seq = 4, Text = "hello" }, CancellationToken.None)).Status.ShouldBe("Running");
    }

    [Theory]
    [InlineData("Running", "Running")]
    [InlineData("Cancelling", "Cancelling")]
    [InlineData(null, "Lost")]
    [InlineData("Failed", "Lost")]
    public async Task TheState_IsRunningCancellingOrLost(string stored, string expected)
    {
        _local.Setup(l => l.HeartbeatAsync(_runId, _runner.RunnerId, 1, It.IsAny<CancellationToken>())).ReturnsAsync(stored == null ? null : new RunPulse(stored, false));

        var state = await Protocol().HeartbeatAsync(_runner, _runId, new RunnerHeartbeatBody { Attempt = 1 }, CancellationToken.None);

        state.Status.ShouldBe(expected);
        state.AwaitingApproval.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApplyThatWaitsForAPerson_IsToldByTheHeartbeatAndTheText_WithTheStatusUnchanged(bool waiting)
    {
        _local.Setup(l => l.HeartbeatAsync(_runId, _runner.RunnerId, 1, It.IsAny<CancellationToken>())).ReturnsAsync(new RunPulse("Running", waiting));
        _local.Setup(l => l.AppendTextAsync(_runId, _runner.RunnerId, 1, 4, "hello", It.IsAny<CancellationToken>())).ReturnsAsync(new TextAppended("Running", false, waiting));

        var heartbeat = await Protocol().HeartbeatAsync(_runner, _runId, new RunnerHeartbeatBody { Attempt = 1 }, CancellationToken.None);
        var text = await Protocol().AppendTextAsync(_runner, _runId, new RunnerTextBody { Attempt = 1, Seq = 4, Text = "hello" }, CancellationToken.None);

        (heartbeat.Status, heartbeat.AwaitingApproval).ShouldBe(("Running", waiting));
        (text.Status, text.AwaitingApproval).ShouldBe(("Running", waiting));
    }

    [Fact]
    public void TheState_IsOnTheWireAsAwaitingApproval_AndAnOldRunnerThatIgnoresItSeesTheSameStatus()
    {
        System.Text.Json.JsonSerializer.Serialize(new RunnerRunStateDto { Status = "Running", AwaitingApproval = true }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)).ShouldBe("{\"status\":\"Running\",\"awaitingApproval\":true}");
    }

    [Fact]
    public async Task OneCall_CarriesAtMostSixtyFourKilobytes_AndNothingIsWrittenForMore()
    {
        var fits = new RunnerTextBody { Attempt = 1, Seq = 1, Text = new string('x', AssistantRunnerLimits.MaxTextBytesPerCall) };
        var tooBig = new RunnerTextBody { Attempt = 1, Seq = 1, Text = new string('x', AssistantRunnerLimits.MaxTextBytesPerCall + 1) };

        _local.Setup(l => l.AppendTextAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new TextAppended("Running", false));

        await Protocol().AppendTextAsync(_runner, _runId, fits, CancellationToken.None);
        await Should.ThrowAsync<RunnerTextTooLongException>(() => Protocol().AppendTextAsync(_runner, _runId, tooBig, CancellationToken.None));
        await Should.ThrowAsync<RunnerTextTooLongException>(() => Protocol().AppendTextAsync(_runner, _runId, new RunnerTextBody { Attempt = 1, Seq = 1, Text = new string('é', AssistantRunnerLimits.MaxTextBytesPerCall / 2 + 1) }, CancellationToken.None));

        _local.Verify(l => l.AppendTextAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ASequenceBelowOne_IsRefused()
    {
        await Should.ThrowAsync<FluentValidation.ValidationException>(() => Protocol().AppendTextAsync(_runner, _runId, new RunnerTextBody { Attempt = 1, Seq = 0, Text = "x" }, CancellationToken.None));
    }

    // ── Finish ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ACompletedAnswer_IsSavedAsTheTurn_AndEndsTheRun_InOneWrite()
    {
        Held();
        Turn("The environments are Dev and Prod.");

        var finished = await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None);

        finished.Status.ShouldBe("Completed");
        _runs.Verify(r => r.CompleteAsync(_runId, 1, It.Is<RunCompletion>(c => c.Messages.Count == 1 && c.Messages[0].Role == ModelRole.Assistant && c.Messages[0].Text == "The environments are Dev and Prod." && c.Usage.InputTokens == 120 && c.Usage.OutputTokens == 45 && c.Events.Single().Kind == AssistantEventKinds.TurnCompleted && c.ClearsLocalTurn), It.IsAny<CancellationToken>()), Times.Once);
        _local.Verify(l => l.RecordAnsweredByAsync(_runId, "1.5.31", "gemini", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheToolCallsTheHarnessMade_BecomeTheMessagesOfTheTurn_FromTheServersOwnRecord()
    {
        Held();
        Turn("Here it is.", new LocalToolCall("call_1", "squid_get_context", "{}", "context text", false, null), new LocalToolCall("call_2", "squid_call_read", "{\"operationId\":\"x\"}", "oops", true, null), new LocalToolCall("call_3", "squid_call_read", "{}", null, false, null));

        await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None);

        _runs.Verify(r => r.CompleteAsync(_runId, 1, It.Is<RunCompletion>(c => c.Messages.Count == 4 && c.Messages[0].Role == ModelRole.Assistant && c.Messages[0].ToolCalls.Count == 3 && c.Messages[0].Text == "Here it is." && c.Messages[1].ToolCallId == "call_1" && c.Messages[1].Text == "context text" && !c.Messages[1].IsError && c.Messages[2].IsError && c.Messages[3].IsError && c.Messages[3].Text == LocalTurnMessages.UnfinishedToolText), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnEmptyAnswer_SavesNoMessage()
    {
        Held();
        Turn(string.Empty);

        await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None);

        _runs.Verify(r => r.CompleteAsync(_runId, 1, It.Is<RunCompletion>(c => c.Messages.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    private PlanApprovalDto Approval(PlanApprovalStatus status = PlanApprovalStatus.Pending) => new() { PlanId = "plan-1", SpaceId = 7, Status = status, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), RunId = _runId, Confirmation = new PlanConfirmationDto { PlanId = "plan-1", Risk = ChangeRisk.High, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), Operations = [] } };

    [Fact]
    public async Task AnApplyThatWaitsForAPerson_PausesTheRun_LikeABuiltInOne_WithThePlaceholderAndTheAwaitingState()
    {
        Held();
        Turn("Applying.", new LocalToolCall("call_1", "squid_plan_deploy", "{}", "preview", false, null), new LocalToolCall("call_2", "squid_apply_plan", ApplyArguments, "Nothing changed. The person was asked", true, "plan-1"));
        _approvals.Setup(a => a.GetAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(Approval());

        var finished = await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None);

        finished.Status.ShouldBe("AwaitingApproval");
        _runs.Verify(r => r.CompleteAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunCompletion>(), It.IsAny<CancellationToken>()), Times.Never);
        _runs.Verify(r => r.PauseAsync(_runId, 1, It.Is<RunPause>(p => p.Awaiting.PlanId == "plan-1" && p.Awaiting.ToolCallId == "call_2" && p.Awaiting.ArgumentsJson == ApplyArguments && p.Messages.Count == 3 && p.Messages[2].Text == AssistantApprovalWait.WaitingText("plan-1") && p.Messages[1].Text == "preview" && p.Events[0].Kind == AssistantEventKinds.TurnCompleted && p.Events[1].Kind == AssistantEventKinds.ApprovalRequested && p.ClearsLocalTurn), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AWaitingApplyWhoseApprovalIsGone_IsJustACompletedAnswer_NothingWaitsOnNothing()
    {
        Held();
        Turn("Applying.", new LocalToolCall("call_2", "squid_apply_plan", ApplyArguments, "Nothing changed.", true, "plan-1"));
        _approvals.Setup(a => a.GetAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync((PlanApprovalDto)null);

        (await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None)).Status.ShouldBe("Completed");

        _runs.Verify(r => r.PauseAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunPause>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARunAPersonStopped_EndsCancelled_WhateverTheHarnessSays_AndItsApprovalIsNotWaitedFor()
    {
        Held("Cancelling");
        Turn("Applying.", new LocalToolCall("call_2", "squid_apply_plan", ApplyArguments, "x", true, "plan-1"));

        (await Protocol().FinishAsync(_runner, _runId, Finish("completed"), CancellationToken.None)).Status.ShouldBe("Cancelled");

        _runs.Verify(r => r.FinishAsync(_runId, 1, It.Is<RunOutcome>(o => o.Status == AssistantRunStatus.Cancelled && o.SavesLocalTurn), It.IsAny<CancellationToken>()), Times.Once);
        _runs.Verify(r => r.PauseAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunPause>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACancelledOutcome_EndsTheRunCancelled()
    {
        Held();

        (await Protocol().FinishAsync(_runner, _runId, Finish("cancelled"), CancellationToken.None)).Status.ShouldBe("Cancelled");
    }

    [Theory]
    [InlineData("HarnessNotSignedIn", AssistantRunErrorKind.HarnessNotSignedIn)]
    [InlineData("HarnessCrashed", AssistantRunErrorKind.HarnessCrashed)]
    [InlineData("HarnessUnavailable", AssistantRunErrorKind.HarnessUnavailable)]
    [InlineData("HarnessLimitReached", AssistantRunErrorKind.HarnessLimitReached)]
    [InlineData("HarnessFailed", AssistantRunErrorKind.HarnessFailed)]
    [InlineData("Internal", AssistantRunErrorKind.HarnessFailed)]
    [InlineData("RunnerRevoked", AssistantRunErrorKind.HarnessFailed)]
    [InlineData("nonsense", AssistantRunErrorKind.HarnessFailed)]
    [InlineData(null, AssistantRunErrorKind.HarnessFailed)]
    public async Task AFailure_IsOneOfTheHarnessKinds_AnythingElseIsHarnessFailed(string kind, AssistantRunErrorKind expected)
    {
        Held();

        var finished = await Protocol().FinishAsync(_runner, _runId, Finish("failed", kind: kind, message: "boom"), CancellationToken.None);

        finished.Status.ShouldBe("Failed");
        _runs.Verify(r => r.FinishAsync(_runId, 1, It.Is<RunOutcome>(o => o.Status == AssistantRunStatus.Failed && o.ErrorKind == expected && o.ErrorMessage.StartsWith(AssistantRunnerProtocolService.SentenceOf(expected)) && o.ErrorMessage.EndsWith("(boom)")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AFailuresText_IsShort_AndHasNoControlCharacters()
    {
        Held();

        await Protocol().FinishAsync(_runner, _runId, Finish("failed", kind: "HarnessCrashed", message: "line one\nline\ttwo\u0007" + new string('x', 1000)), CancellationToken.None);

        _runs.Verify(r => r.FinishAsync(_runId, 1, It.Is<RunOutcome>(o => !o.ErrorMessage.Any(char.IsControl) && o.ErrorMessage.Length <= AssistantRunnerProtocolService.SentenceOf(AssistantRunErrorKind.HarnessCrashed).Length + AssistantRunnerLimits.MaxErrorMessageLength + 3), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnOutcomeThatIsNoneOfThree_IsRefused_BeforeAnythingIsLookedAt()
    {
        await Should.ThrowAsync<FluentValidation.ValidationException>(() => Protocol().FinishAsync(_runner, _runId, Finish("approved"), CancellationToken.None));

        _local.VerifyNoOtherCalls();
    }

    // ── Another computer's run, a stale attempt, a repeated finish ──────────

    [Fact]
    public async Task ARunThatIsNotThisComputers_IsLost_AndNothingIsWrittenOrRead()
    {
        _local.Setup(l => l.FindRunAsync(_runId, _runner.RunnerId, It.IsAny<CancellationToken>())).ReturnsAsync((LocalRunState)null);

        (await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None)).Status.ShouldBe("Lost");

        _runs.VerifyNoOtherCalls();
        _local.Verify(l => l.LoadTurnAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _local.Verify(l => l.RecordAnsweredByAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AStaleAttempt_IsLost_AndWritesNothing()
    {
        Held(attempt: 3);

        (await Protocol().FinishAsync(_runner, _runId, Finish(attempt: 1), CancellationToken.None)).Status.ShouldBe("Lost");

        _runs.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Completed", "Completed")]
    [InlineData("Failed", "Failed")]
    [InlineData("Cancelled", "Cancelled")]
    [InlineData("AwaitingApproval", "AwaitingApproval")]
    [InlineData("Queued", "AwaitingApproval")]
    public async Task ARepeatedFinish_GetsTheAnswerTheFirstOneGot_AndWritesNothingAgain(string status, string expected)
    {
        Held(status);

        (await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None)).Status.ShouldBe(expected);

        _runs.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnAttemptTheFenceRefused_IsLost()
    {
        Held();
        Turn("x");
        _runs.Setup(r => r.CompleteAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<RunCompletion>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        (await Protocol().FinishAsync(_runner, _runId, Finish(), CancellationToken.None)).Status.ShouldBe("Lost");
    }
}
