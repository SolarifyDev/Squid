using System.Linq;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Enums.Assistant;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Plans;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>
/// The server's worker and a run of a person's own computer: it takes the run only to settle the approval it waited for (the same pipeline step as for a built-in run: the plan is applied by the server, once, the placeholder replaced), and the same write puts the run
/// back in the queue for that computer with the outcome as its next input. It never needs the built-in assistant, never calls a model, and a run that may no longer work (computer removed, person gone, "My computer" off) ends instead.
/// </summary>
public class AssistantRunLocalSettlementTests
{
    private const string PlanId = "plan-abc";
    private const string ApplyArguments = "{\"token\":\"t\",\"spaceId\":7}";

    private readonly InMemoryRunStore _store = new();
    private readonly FakeAssistantModelDataProvider _settings = new();
    private readonly RunGateKit _gate;
    private readonly Mock<IPlanApprovals> _approvals = new();
    private readonly Mock<IAssistantRunnerWake> _runnerWake = new();
    private readonly ScriptedToolExecutor _tools;
    private readonly Guid _runId = Guid.NewGuid();
    private readonly Guid _runnerId = Guid.NewGuid();

    private PlanApprovalStatus _approvalStatus = PlanApprovalStatus.Approved;
    private AssistantToolResult _applyAnswer = new("The deployment was created.", false, null);

    public AssistantRunLocalSettlementTests()
    {
        _gate = new RunGateKit(_settings);
        _tools = new ScriptedToolExecutor(call => _applyAnswer);
        _store.Owner = new RunOwner(42, 7, "t") { Engine = "local", RunnerId = _runnerId, Harness = "antigravity" };
        _store.HeldAttempt = 2;
        _store.Messages.Add(ModelMessage.FromUser("deploy 1.0 to Dev"));
        _store.Messages.Add(ModelMessage.FromAssistant("Applying.", [new ModelToolCall("c2", McpTools.ApplyPlan, ApplyArguments)]));
        _store.Messages.Add(ModelMessage.FromToolResult("c2", AssistantApprovalWait.WaitingText(PlanId)));
        _approvals.Setup(a => a.GetAsync(PlanId, 42, It.IsAny<CancellationToken>())).ReturnsAsync(() => new PlanApprovalDto { PlanId = PlanId, SpaceId = 7, Status = _approvalStatus, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), RunId = _runId });
    }

    private ClaimedRun Settling() => new(_runId, Guid.NewGuid(), 2, AssistantRunStatus.Running) { Local = true, Awaiting = new AwaitingApproval(PlanId, "c2", ApplyArguments, DateTimeOffset.UtcNow) };

    private async Task RunAsync(ClaimedRun claim)
    {
        var space = new Mock<ISpaceDataProvider>();
        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);
        var models = new ModelClientRegistry([new ScriptedModel((_, _) => throw new InvalidOperationException("a run of a person's own computer never calls the server's model"))]);

        await new AssistantRunExecution(_store, _settings, models, _tools, catalog, space.Object, _gate.Gate, _approvals.Object, new ImmediateRetryPacing(), _runnerWake.Object).RunAsync(claim, CancellationToken.None);
    }

    [Fact]
    public async Task AnApprovedPlan_IsAppliedOnce_ByTheServer_ThePlaceholderIsReplaced_AndTheRunGoesBackToItsComputerWithTheOutcome()
    {
        await RunAsync(Settling());

        _tools.Calls.Single().ToolName.ShouldBe(McpTools.ApplyPlan);
        _tools.Calls.Single().ArgumentsJson.ShouldBe(ApplyArguments);
        _tools.Calls.Single().RunId.ShouldBe(_runId);
        _store.Messages.Last().Text.ShouldBe("The deployment was created.");
        _store.Resolved.NextInput.ShouldStartWith($"The person approved plan {PlanId}");
        _store.Resolved.NextInput.ShouldContain("The deployment was created.");
        _store.Kinds.ShouldBe([AssistantEventKinds.ApprovalDecided, AssistantEventKinds.ToolFinished]);
        _store.Ended.ShouldBeFalse("the run is not ended here: the same write queued it again");
        _runnerWake.Verify(w => w.Signal(_runnerId), Times.Once);
    }

    [Theory]
    [InlineData(PlanApprovalStatus.Rejected, "rejected")]
    [InlineData(PlanApprovalStatus.Pending, "expired")]
    public async Task ARejectedOrExpiredApproval_AppliesNothing_AndTheComputerIsToldSo(PlanApprovalStatus status, string word)
    {
        _approvalStatus = status;

        await RunAsync(Settling());

        _tools.Calls.ShouldBeEmpty();
        _store.Resolved.NextInput.ShouldStartWith($"About plan {PlanId}:");
        _store.Resolved.NextInput.ShouldContain(word);
        _store.Ended.ShouldBeFalse();
        _runnerWake.Verify(w => w.Signal(_runnerId), Times.Once);
    }

    [Fact]
    public async Task AFailedApply_IsWhatTheComputerIsToldToo_NotHidden()
    {
        _applyAnswer = new AssistantToolResult("The plan drifted.", true, null);

        await RunAsync(Settling());

        _store.Resolved.NextInput.ShouldContain("The plan drifted.");
        _store.Resolved.Replacement.IsError.ShouldBeTrue();
    }

    [Fact]
    public async Task ARunWithNothingToSettle_IsFailedAsInternal_NotHandedBack()
    {
        await RunAsync(new ClaimedRun(_runId, Guid.NewGuid(), 2, AssistantRunStatus.Running) { Local = true });

        _store.Ended.ShouldBeTrue();
        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Failed);
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.Internal);
        _runnerWake.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WhenTheComputerWasRemoved_TheRunEnds_AsRunnerRevoked_AndNothingIsApplied()
    {
        _gate.Runners.Setup(r => r.FindAsync(_runnerId, It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantRunnerRecord(_runnerId, 42, "n", "p", "v", "h", "[]", DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, false));

        await RunAsync(Settling());

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.RunnerRevoked);
        _tools.Calls.ShouldBeEmpty();
        _store.Resolved.ShouldBeNull();
    }

    [Fact]
    public async Task WhenTheComputerIsAnotherPersons_TheRunEnds_NothingIsApplied()
    {
        _gate.Runners.Setup(r => r.FindAsync(_runnerId, It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantRunnerRecord(_runnerId, 99, "n", "p", "v", "h", "[]", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, true));

        await RunAsync(Settling());

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.RunnerRevoked);
        _tools.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhenMyComputerWasSwitchedOff_TheRunEnds_AsAssistantDisabled_NothingIsApplied()
    {
        await _settings.SaveAsync(new AssistantModelSettings { Enabled = false, Options = AssistantModelOptionsJson.Serialize(new AssistantModelOptions { AllowLocalEngines = false }) }, CancellationToken.None);

        await RunAsync(Settling());

        _store.Outcome.ShouldNotBeNull($"ended {_store.Ended}; resolved {_store.Resolved != null}; events {string.Join(',', _store.Kinds)}");
        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _tools.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ThePersonLeavingTheSpace_EndsTheRun_NothingIsApplied()
    {
        _gate.Membership.Setup(m => m.IsMemberAsync(42, 7, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await RunAsync(Settling());

        _store.Outcome.ErrorKind.ShouldBe(AssistantRunErrorKind.AssistantDisabled);
        _tools.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARunBeingCancelled_IsEndedCancelled_NotSettled()
    {
        await RunAsync(new ClaimedRun(_runId, Guid.NewGuid(), 2, AssistantRunStatus.Cancelling) { Local = true, Awaiting = Settling().Awaiting });

        _store.Outcome.Status.ShouldBe(AssistantRunStatus.Cancelled);
        _tools.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARunTheServerLost_WritesNothing_AndWakesNothing()
    {
        _store.HeldAttempt = 5;

        await RunAsync(Settling());

        _store.Resolved.ShouldBeNull();
        _store.Ended.ShouldBeFalse();
        _runnerWake.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheBuiltInAssistantBeingOff_DoesNotMatter_ForARunOfAPersonsComputer()
    {
        await _settings.SaveAsync(new AssistantModelSettings { Enabled = false }, CancellationToken.None);

        await RunAsync(Settling());

        _store.Resolved.NextInput.ShouldNotBeNull();
    }
}
