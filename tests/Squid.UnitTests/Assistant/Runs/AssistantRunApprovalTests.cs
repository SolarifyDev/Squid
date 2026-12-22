using System.Linq;
using System.Text.Json;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Plans;
using Squid.Core.Services.Assistant.Settings;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>
/// A run that waits for a person's approval: the pure rules (when a refusal makes it wait, what an approval row means after the wait, the event payloads) and the pipeline over an in-memory store with the real
/// store's fence: it pauses in one write with the awaiting state, and a run claimed with something it waited for settles that first (apply or say why not), replaces the placeholder and carries on.
/// </summary>
public class AssistantRunApprovalTests
{
    private const string PlanId = "plan-abc";
    private const string ApplyArguments = "{\"token\":\"t\",\"spaceId\":7}";
    private const string RefusedJson = "{\"errorKind\":\"ConfirmationRequired\",\"data\":{\"planId\":\"plan-abc\"}}";

    private readonly InMemoryRunStore _store = new();
    private readonly FakeAssistantModelDataProvider _settings = new();
    private readonly RunGateKit _gate;
    private readonly Mock<IPlanApprovals> _approvals = new();
    private readonly ImmediateRetryPacing _pacing = new();
    private readonly ScriptedToolExecutor _tools;
    private readonly Guid _runId = Guid.NewGuid();

    private ScriptedModel _model;
    private AssistantToolResult _applyAnswer;
    private Guid? _approvalRunId;
    private PlanApprovalStatus _approvalStatus = PlanApprovalStatus.Pending;
    private string _refusalJson = RefusedJson;

    public AssistantRunApprovalTests()
    {
        _store.Messages.Add(ModelMessage.FromUser("deploy release 1.0 to Dev"));
        _approvalRunId = _runId;
        _gate = new RunGateKit(_settings);
        _tools = new ScriptedToolExecutor(call => call.ToolName == McpTools.ApplyPlan ? ApplyAnswer() : new AssistantToolResult("read ok", false, null));
                _approvals.Setup(a => a.GetAsync(PlanId, 42, It.IsAny<CancellationToken>())).ReturnsAsync(() => Approval());
        _settings.SaveAsync(new AssistantModelSettings { Enabled = true, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(new AssistantModelOptions { MaxConcurrentRuns = 2, MaxSteps = 10, MaxOutputTokens = 1000 }) }, CancellationToken.None).GetAwaiter().GetResult();
    }

    // The refusal the apply answers while a person has not approved: the server's own error kind, with the plan in its data.
    private AssistantToolResult ApplyAnswer() => _applyAnswer ?? new AssistantToolResult("Plan needs approval", true, _refusalJson);

    private PlanApprovalDto Approval() => new() { PlanId = PlanId, SpaceId = 7, Status = _approvalStatus, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), RunId = _approvalRunId, Confirmation = new PlanConfirmationDto { PlanId = PlanId, Risk = ChangeRisk.High, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), Operations = [new PlanOperationSummaryDto { Ref = "deploy", OperationId = "Deployment_CreateDeployment", Summary = "Deploys release 1.0 to Dev" }] } };

    private async Task RunAsync(ClaimedRun claim)
    {
        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);
        var execution = new AssistantRunExecution(_store, _settings, new ModelClientRegistry([_model]), _tools, catalog, space.Object, _gate.Gate, _approvals.Object, _pacing, new Squid.Core.Services.Assistant.Runners.AssistantRunnerWake());

        await execution.RunAsync(claim, CancellationToken.None);
    }

    private ClaimedRun Fresh() => new(_runId, Guid.NewGuid(), 1, AssistantRunStatus.Running);

    private ClaimedRun ResumedAfterWaiting() => new(_runId, Guid.NewGuid(), 2, AssistantRunStatus.Running) { Awaiting = new AwaitingApproval(PlanId, "c2", ApplyArguments, DateTimeOffset.UtcNow) };

    private static ModelToolCall Read(string id) => new(id, "squid_call_read", "{}");

    private static ModelToolCall Apply(string id) => new(id, McpTools.ApplyPlan, ApplyArguments);

    // The conversation a paused run left: the user's ask, the assistant's turn with its apply, and the placeholder that stands in for the apply's result.
    private void LeavePausedConversation()
    {
        _store.HeldAttempt = 2;
        _store.Messages.Add(ModelMessage.FromAssistant("Applying.", [Apply("c2")]));
        _store.Messages.Add(ModelMessage.FromToolResult("c2", AssistantApprovalWait.WaitingText(PlanId)));
    }

    // ── Pure rules ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(McpTools.ApplyPlan, true, RefusedJson, PlanId)]
    [InlineData("squid_call_read", true, RefusedJson, null)]
    [InlineData(McpTools.ApplyPlan, false, RefusedJson, null)]
    [InlineData(McpTools.ApplyPlan, true, "{\"errorKind\":\"AssistantProtectedEnvironment\",\"data\":{\"planId\":\"plan-abc\"}}", null)]
    [InlineData(McpTools.ApplyPlan, true, "{\"errorKind\":\"ConfirmationRequired\"}", null)]
    [InlineData(McpTools.ApplyPlan, true, "not json", null)]
    [InlineData(McpTools.ApplyPlan, true, null, null)]
    public void OnlyAnApplyRefusedForWantOfConfirmation_NamesAPlanToWaitFor(string tool, bool isError, string structured, string expected)
    {
        AssistantApprovalWait.RefusedPlanId(tool, new AssistantToolResult("text", isError, structured)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(PlanApprovalStatus.Pending, true, true)]
    [InlineData(PlanApprovalStatus.Pending, false, false)]
    [InlineData(PlanApprovalStatus.Approved, true, false)]
    [InlineData(PlanApprovalStatus.Rejected, true, false)]
    public void ARunWaitsOnlyForAPendingApprovalItAskedForItself(PlanApprovalStatus status, bool ofThisRun, bool waits)
    {
        var approval = new PlanApprovalDto { Status = status, RunId = ofThisRun ? _runId : Guid.NewGuid() };

        AssistantApprovalWait.IsWaitedOnBy(approval, _runId).ShouldBe(waits);
        AssistantApprovalWait.IsWaitedOnBy(null, _runId).ShouldBeFalse();
        AssistantApprovalWait.IsWaitedOnBy(new PlanApprovalDto { Status = PlanApprovalStatus.Pending, RunId = null }, _runId).ShouldBeFalse();
    }

    [Theory]
    [InlineData(PlanApprovalStatus.Approved, AssistantApprovalOutcome.Approved)]
    [InlineData(PlanApprovalStatus.Consumed, AssistantApprovalOutcome.Approved)]
    [InlineData(PlanApprovalStatus.Rejected, AssistantApprovalOutcome.Rejected)]
    [InlineData(PlanApprovalStatus.Pending, AssistantApprovalOutcome.Expired)]
    [InlineData(null, AssistantApprovalOutcome.Expired)]
    public void AnApprovalRow_MapsToTheOutcomeOfTheWait(PlanApprovalStatus? status, AssistantApprovalOutcome expected)
    {
        AssistantApprovalWait.OutcomeOf(status).ShouldBe(expected);
    }

    [Fact]
    public void TheEventPayloads_CarryTheServersConfirmation_AndTheOutcomeByName()
    {
        var awaiting = new AwaitingApproval(PlanId, "c2", ApplyArguments, new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        var requested = JsonDocument.Parse(AssistantApprovalWait.RequestedPayload(awaiting, Approval().Confirmation)).RootElement;
        var decided = JsonDocument.Parse(AssistantApprovalWait.DecidedPayload(PlanId, AssistantApprovalOutcome.Rejected)).RootElement;

        requested.GetProperty("planId").GetString().ShouldBe(PlanId);
        requested.GetProperty("toolCallId").GetString().ShouldBe("c2");
        requested.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(awaiting.Until);
        requested.GetProperty("confirmation").GetProperty("planId").GetString().ShouldBe(PlanId);
        requested.GetProperty("confirmation").GetProperty("risk").GetString().ShouldBe("High");
        requested.GetProperty("confirmation").GetProperty("operations")[0].GetProperty("summary").GetString().ShouldBe("Deploys release 1.0 to Dev");
        decided.GetProperty("outcome").GetString().ShouldBe("rejected");
        decided.GetProperty("planId").GetString().ShouldBe(PlanId);
    }

    // ── Pause ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ARefusedApplyOfThisRun_PausesTheRun_InOneWrite_WithTheTurnSoFar()
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.ToolCalls("Let me check and apply.", Read("c1"), Apply("c2"), Read("c3")));

        await RunAsync(Fresh());

        var pause = _store.Paused;

        pause.Awaiting.PlanId.ShouldBe(PlanId);
        pause.Awaiting.ToolCallId.ShouldBe("c2");
        pause.Awaiting.ArgumentsJson.ShouldBe(ApplyArguments, "the exact arguments the model sent");
        pause.Messages.Select(m => m.Role).ShouldBe([ModelRole.Assistant, ModelRole.ToolResult, ModelRole.ToolResult, ModelRole.ToolResult]);
        pause.Messages[1].Text.ShouldBe("read ok");
        pause.Messages[2].Text.ShouldBe(AssistantApprovalWait.WaitingText(PlanId));
        pause.Messages[3].IsError.ShouldBeTrue("a call after the waiting one is answered as not run, so every call of the turn has a result");
        pause.Messages.Skip(1).Select(m => m.ToolCallId).ShouldBe(["c1", "c2", "c3"]);
        _tools.Calls.Select(c => c.ToolName).ShouldBe(["squid_call_read", McpTools.ApplyPlan]);
        _model.Requests.Count.ShouldBe(1, "the model is not asked again while the person decides");
        _store.Ended.ShouldBeFalse("a paused run is not finished");
        _store.Outcome.ShouldBeNull();
    }

    [Fact]
    public async Task ThePause_EmitsTurnCompletedThenApprovalRequested_WithTheConfirmationFromTheApprovalRow()
    {
        _model = new ScriptedModel((_, _) => ScriptedModel.ToolCalls(null, Apply("c2")));

        await RunAsync(Fresh());

        _store.Kinds.ShouldBe([AssistantEventKinds.RunStarted, AssistantEventKinds.ToolStarted, AssistantEventKinds.TurnCompleted, AssistantEventKinds.ApprovalRequested]);

        var requested = JsonDocument.Parse(_store.Events.Last().PayloadJson).RootElement;

        requested.GetProperty("confirmation").GetProperty("operations")[0].GetProperty("operationId").GetString().ShouldBe("Deployment_CreateDeployment");
        requested.GetProperty("toolCallId").GetString().ShouldBe("c2");
    }

    [Fact]
    public async Task AnApprovalAskedForByAnotherRun_DoesNotPauseThisOne_TheModelSeesTheRefusal()
    {
        _approvalRunId = Guid.NewGuid();
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Apply("c2")) : ScriptedModel.Text("It needs approval."));

        await RunAsync(Fresh());

        _store.Paused.ShouldBeNull();
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
        _model.Requests[1].Messages.Last().Text.ShouldBe("Plan needs approval");
    }

    [Fact]
    public async Task ARefusalThatIsNotConfirmationRequired_DoesNotPause_AndNothingIsLookedUp()
    {
        _refusalJson = "{\"errorKind\":\"AssistantProtectedEnvironment\",\"data\":{\"planId\":\"plan-abc\"}}";
        _model = new ScriptedModel((n, _) => n == 1 ? ScriptedModel.ToolCalls(null, Apply("c2")) : ScriptedModel.Text("Not allowed."));

        await RunAsync(Fresh());

        _store.Paused.ShouldBeNull();
        _approvals.Verify(a => a.GetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APauseTheAttemptNoLongerHolds_WritesNothing_AndEndsNothing()
    {
        _store.HeldAttempt = 2;
        _model = new ScriptedModel((_, _) => ScriptedModel.ToolCalls(null, Apply("c2")));

        await RunAsync(Fresh());

        _store.Paused.ShouldBeNull();
        _store.Outcome.ShouldBeNull();
    }

    // ── Resume ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnApprovedRun_AppliesWithTheStoredArguments_ReplacesThePlaceholder_AndTheModelAnswers()
    {
        LeavePausedConversation();
        _approvalStatus = PlanApprovalStatus.Approved;
        _applyAnswer = new AssistantToolResult("Applied: task 5", false, "{}");
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("Deployed."));

        await RunAsync(ResumedAfterWaiting());

        _tools.Calls.Single().ShouldBe(new AssistantToolCall(42, 7, McpTools.ApplyPlan, ApplyArguments) { RunId = _runId });
        _store.Messages.Select(m => m.Role).ShouldBe([ModelRole.User, ModelRole.Assistant, ModelRole.ToolResult, ModelRole.Assistant], "the placeholder is replaced, not followed by a duplicate");
        _store.Messages[2].Text.ShouldBe("Applied: task 5");
        _model.Requests.Single().Messages[2].Text.ShouldBe("Applied: task 5");
        _store.Kinds.ShouldBe([AssistantEventKinds.RunResumed, AssistantEventKinds.ApprovalDecided, AssistantEventKinds.ToolFinished, AssistantEventKinds.TextDelta, AssistantEventKinds.TurnCompleted]);
        _store.Events[1].PayloadJson.ShouldBe(AssistantApprovalWait.DecidedPayload(PlanId, AssistantApprovalOutcome.Approved), "the payload is the same on every attempt that writes it");
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
    }

    [Fact]
    public async Task ARunWhoseApplyAlreadyConsumedTheApproval_AppliesAgain_SoACrashAfterTheApplyStillSettles()
    {
        LeavePausedConversation();
        _approvalStatus = PlanApprovalStatus.Consumed;
        _applyAnswer = new AssistantToolResult("Applied: task 5 (replayed)", false, "{}");
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("Deployed."));

        await RunAsync(ResumedAfterWaiting());

        _tools.Calls.Single().ToolName.ShouldBe(McpTools.ApplyPlan);
        _store.Messages[2].Text.ShouldBe("Applied: task 5 (replayed)");
    }

    [Theory]
    [InlineData(PlanApprovalStatus.Rejected, "rejected", "The person rejected this plan")]
    [InlineData(PlanApprovalStatus.Pending, "expired", "The approval expired before anyone decided")]
    public async Task ARejectedOrExpiredApproval_AppliesNothing_AndTheModelIsToldSo(PlanApprovalStatus status, string outcome, string told)
    {
        LeavePausedConversation();
        _approvalStatus = status;
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("Understood."));

        await RunAsync(ResumedAfterWaiting());

        _tools.Calls.ShouldBeEmpty();
        _store.Messages[2].Text.ShouldStartWith(told);
        _model.Requests.Single().Messages[2].Text.ShouldStartWith(told);
        JsonDocument.Parse(_store.Events.Single(e => e.Kind == AssistantEventKinds.ApprovalDecided).PayloadJson).RootElement.GetProperty("outcome").GetString().ShouldBe(outcome);
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Completed);
    }

    [Fact]
    public async Task AnApprovalThatIsGone_IsToldAsExpired()
    {
        LeavePausedConversation();
        _approvals.Setup(a => a.GetAsync(PlanId, 42, It.IsAny<CancellationToken>())).ReturnsAsync((PlanApprovalDto)null);
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("Understood."));

        await RunAsync(ResumedAfterWaiting());

        _tools.Calls.ShouldBeEmpty();
        _store.Messages[2].Text.ShouldStartWith("The approval expired");
    }

    [Fact]
    public async Task ASettlementTheAttemptNoLongerHolds_ReplacesNothing_AndTheModelIsNotAsked()
    {
        LeavePausedConversation();
        _approvalStatus = PlanApprovalStatus.Rejected;
        _store.HeldAttempt = 3;
        _model = new ScriptedModel((_, _) => ScriptedModel.Text("never"));

        await RunAsync(ResumedAfterWaiting());

        _store.Resolved.ShouldBeNull();
        _model.Requests.ShouldBeEmpty();
    }
}
