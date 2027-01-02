using System.Linq;
using System.Net;
using System.Text.Json;
using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Api.Errors;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Plans;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.Plans;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Events;
using Squid.Message.Models.Plans;

using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// The apply loop of <see cref="PlanService"/> with a real token codec and request hash, and every store faked: how an operation's failure, a
/// cancellation of the call and a plan applying a plan end, and that the outcome is recorded whatever happened once the token was taken.
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public class PlanApplyRunTests
{
    private const int UserId = 7;

    private static readonly DateTime Lock = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IMediator> _mediator = new();
    private readonly Mock<IAppliedPlans> _applied = new();
    private readonly Mock<IEventService> _events = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IPlanSecretResolver> _secrets = new();
    private readonly Mock<IAgentRiskGate> _gate = new();
    private readonly Mock<Squid.Core.Services.Plans.Approvals.IPlanApprovals> _approvals = new();
    private readonly Mock<IResourceStateStamps> _stamps = new();
    private readonly PlanRequestHash _requestHash = new(JwtKey());
    private readonly PlanTokenCodec _tokens = new(JwtKey());
    private readonly List<PlanOperationDto> _operations = [Operation("a"), Operation("b"), Operation("c")];

    private PlanService _service;

    public PlanApplyRunTests()
    {
        _applied.Setup(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Lock);
        _applied.Setup(a => a.HoldAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(Lock);
        _applied.Setup(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _stamps.Setup(s => s.StampAsync(It.IsAny<ResourceKind>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<int, string>());
        _service = Service();
    }

    [Fact]
    public async Task ATimeoutInsideAnOperation_FailsThatOperation_ItIsNotACancellationOfTheCall()
    {
        Sends(_ => Created(), _ => throw new TaskCanceledException("the HTTP client timed out"));

        var result = await _service.ApplyAsync(Command(), CancellationToken.None);

        result.Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        result.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Failed, PlanOperationStatus.NotRun]);
        RecordedStatus().ShouldBe("PartiallyApplied");
    }

    [Fact]
    public async Task ARunRunbook503Envelope_FailsTheStep_PreservesResume_AndRetriesCleanlyOnResume()
    {
        _operations.Clear();
        _operations.Add(Operation("a"));
        _operations.Add(new PlanOperationDto { Ref = "run", OperationId = "Runbook_Run", Body = JsonSerializer.SerializeToElement(new { projectId = 2, environmentId = 3 }) });
        _operations.Add(Operation("c"));

        Sends(_ => Created());
        _mediator.SetupSequence(m => m.SendAsync<RunRunbookCommand, RunRunbookResponse>(It.IsAny<RunRunbookCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunRunbookResponse
            {
                Code = HttpStatusCode.ServiceUnavailable,
                Msg = "Runbook execution could not be dispatched to the background queue.",
                Data = new RunbookRunDto { Id = 10, RunbookId = 1 }
            })
            .ReturnsAsync(new RunRunbookResponse
            {
                Code = HttpStatusCode.Accepted,
                Data = new RunbookRunDto { Id = 11, RunbookId = 1 }
            });

        _service = Service(new FixedBinder(op => op.OperationId == "Runbook_Run"
            ? new BoundOperation(new RunRunbookCommand { Id = 1, ProjectId = 2, EnvironmentId = 3, SpaceId = 1 }, "POST", typeof(RunRunbookResponse), ["Id"], [])
            : Bound()));

        var first = await _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None);

        first.Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        first.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Failed, PlanOperationStatus.NotRun]);
        first.Operations[1].Errors.ShouldHaveSingleItem().Message.ShouldContain("could not be dispatched");
        _secrets.Verify(s => s.ReleaseAsync("plan-1", CancellationToken.None), Times.Never);
        _applied.Verify(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), Lock, CancellationToken.None), Times.Once);

        // Resume: op 0 completed (replayed by idempotency), op 1 was abandoned on 503 so it retries and succeeds.
        _applied.Setup(a => a.FindAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AppliedPlan([], new HashSet<int> { 0 }));
        _applied.Setup(a => a.TryResumeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(Lock);

        var resumed = await _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None);

        resumed.Status.ShouldBe(PlanApplyStatus.Applied);
        resumed.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Applied, PlanOperationStatus.Applied]);
        _mediator.Verify(m => m.SendAsync<RunRunbookCommand, RunRunbookResponse>(It.IsAny<RunRunbookCommand>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ACancelledCall_StopsThePlan_YetRecordsItAsInterrupted_AndLetsGoOfTheToken()
    {
        using var cancellation = new CancellationTokenSource();
        Sends(_ => Created(), _ => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); });

        await Should.ThrowAsync<OperationCanceledException>(() => _service.ApplyAsync(Command(), cancellation.Token));

        RecordedStatus().ShouldBe("Interrupted");
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), CancellationToken.None), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(CancellationToken.None), Times.Once, "the call saves nothing when it throws, so the event is saved here");
        _applied.Verify(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), Lock, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task AnApplyThatLostTheTokenToAResumer_Stops_SaysSoInItsEvent_AndLeavesTheTokenAlone()
    {
        Sends(_ => Created());
        _applied.SetupSequence(a => a.HoldAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(Lock).ReturnsAsync((DateTime?)null);

        var result = await _service.ApplyAsync(Command(), CancellationToken.None);

        result.Status.ShouldBe(PlanApplyStatus.Interrupted);
        result.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.NotRun, PlanOperationStatus.NotRun]);
        Recorded().Superseded.ShouldBeTrue();
        _applied.Verify(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnEventStoreThatFails_DoesNotFailAFinishedPlan_AndTheTokenIsStillLetGo()
    {
        Sends(_ => Created());
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("event store down"));

        var result = await _service.ApplyAsync(Command(), CancellationToken.None);

        result.Status.ShouldBe(PlanApplyStatus.Applied);
        _applied.Verify(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), Lock, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task AnEventStoreThatFails_NeverReplacesWhatStoppedThePlan()
    {
        using var cancellation = new CancellationTokenSource();
        Sends(_ => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); });
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("event store down"));
        _applied.Setup(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("database down"));

        await Should.ThrowAsync<OperationCanceledException>(() => _service.ApplyAsync(Command(), cancellation.Token));

        _applied.Verify(a => a.FinishAsync(It.IsAny<PlanTokenPayload>(), Lock, CancellationToken.None), Times.Once, "letting go of the token is tried even after the event failed");
    }

    [Fact]
    public async Task AnOperationThatAppliesAPlan_IsRefused_AndThePlanAroundItCarriesOn()
    {
        Sends(_ => throw new InvalidOperationException("never sent"));
        _mediator.Setup(m => m.SendAsync<ApplyPlanCommand, ApplyPlanResponse>(It.IsAny<ApplyPlanCommand>(), It.IsAny<CancellationToken>())).Returns<ApplyPlanCommand, CancellationToken>(async (nested, ct) => new ApplyPlanResponse { Data = await _service.ApplyAsync(nested, ct) });
        _service = Service(new FixedBinder(o => o.OperationId == "nested" ? new BoundOperation(new ApplyPlanCommand { Token = "x", Operations = [Operation("z")] }, "POST", typeof(ApplyPlanResponse), [], []) : Bound()));
        _operations.Insert(0, new PlanOperationDto { Ref = "n", OperationId = "nested" });

        var result = await _service.ApplyAsync(Command(), CancellationToken.None);

        result.Operations[0].Status.ShouldBe(PlanOperationStatus.Failed);
        result.Operations[0].Errors.ShouldHaveSingleItem().Message.ShouldBe(new PlanNestedApplyException().Message);
        result.PlanId.ShouldBe(_tokens.Read(Command().Token, DateTimeOffset.UtcNow).Id, "the outer plan's context survives the refused one");
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ATokenAnotherApplyHolds_IsRefusedAsInProgress_BeforeAnythingRuns()
    {
        _applied.Setup(a => a.FindAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AppliedPlan([], new HashSet<int>()));
        _applied.Setup(a => a.TryResumeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync((DateTime?)null);

        await Should.ThrowAsync<PlanApplyInProgressException>(() => _service.ApplyAsync(Command(), CancellationToken.None));

        _mediator.VerifyNoOtherCalls();
        _events.VerifyNoOtherCalls();
    }

    // An operation that referred to an earlier result was previewed with a placeholder there; once resolved, an AI agent's operation that turns
    // out to touch a protected environment stops with ConfirmationRequired unless that protected environment was already shown in a High plan.
    [Theory]
    [InlineData(true, false, false, PlanOperationStatus.Failed)]   // an agent, a reference, a newly discovered protected env on Low plan: stopped
    [InlineData(true, true, false, PlanOperationStatus.Failed)]    // an agent, a reference, a newly discovered protected env on High plan: stopped
    [InlineData(true, true, true, PlanOperationStatus.Applied)]    // the same, when the protected env was already shown at preview on High plan: runs
    [InlineData(false, false, false, PlanOperationStatus.Applied)] // not an agent: protection weighs nothing
    public async Task AReferencedOperationReachingAProtectedEnvironment_NeedsAConfirmedPlan(bool aiAgent, bool planIsHigh, bool previewedProtectedEnv, PlanOperationStatus expected)
    {
        var dryRun = new DryRunScope();
        var origin = new Mock<ICallerOriginAccessor>();
        var protectedEnvironments = new Mock<IProtectedEnvironmentReasons>();
        var prodReason = new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 9, EnvironmentName = "Production" };
        origin.SetupGet(o => o.IsAiAgent).Returns(aiAgent);
        protectedEnvironments.Setup(p => p.OfOperationAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<IReadOnlyCollection<PlanTargetDto>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(previewedProtectedEnv ? [prodReason] : []);
        protectedEnvironments.Setup(p => p.OfMessageAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync([prodReason]);
        Sends(command => dryRun.IsMarked(command) ? throw new Squid.Core.Middlewares.DryRun.DryRunHaltException(command.GetType()) : Created());
        _service = Service(new FixedBinder(o => o.Ref == "b" ? Bound([new PlanReferenceSite("Name", "a", "/name")]) : Bound()), origin.Object, protectedEnvironments.Object, dryRun);

        var result = await _service.ApplyAsync(Command(planIsHigh ? ChangeRisk.High : ChangeRisk.Low, confirmed: planIsHigh), CancellationToken.None);

        result.Operations[1].Status.ShouldBe(expected);

        if (expected == PlanOperationStatus.Failed) result.Operations[1].Errors.ShouldHaveSingleItem().Code.ShouldBe(PlanConfirmationRequiredException.ErrorKind);
    }

    // ── Approvals ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AnUnconfirmedHighPlan_IsRecordedAsPending_BeforeItIsRefused()
    {
        _service = SummarizingService();

        var refused = await Should.ThrowAsync<PlanConfirmationRequiredException>(() => _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None));

        _approvals.Verify(a => a.RecordPendingAsync(It.Is<PlanTokenPayload>(t => t.Id == "plan-1"), It.Is<PlanConfirmationDto>(c => c.PlanId == "plan-1"), It.IsAny<PlanApprovalRequesterDto>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        refused.Confirmation.PlanId.ShouldBe("plan-1");
        _applied.Verify(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARejectedPlan_IsRefusedAsRejected_EvenWithTheCallersOwnConfirmation_AndNothingIsTaken()
    {
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Rejected);

        await Should.ThrowAsync<PlanRejectedException>(() => _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None));

        _applied.Verify(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mediator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ALegacyConfirmation_KeepsTakingTheTokenAsBefore_AndNeverTouchesAnApproval()
    {
        Sends(_ => Created());

        var result = await _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None);

        result.Status.ShouldBe(PlanApplyStatus.Applied);
        _applied.Verify(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Once);
        _applied.Verify(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
        _approvals.Verify(a => a.RecordPendingAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<PlanConfirmationDto>(), It.IsAny<PlanApprovalRequesterDto>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnApprovedPlan_IsTakenWithItsApproval_NotWithThePlainTake_AndTheEventSaysSo()
    {
        Sends(_ => Created());
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
        _applied.Setup(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApprovedTakeResult(ApprovedTake.Taken, Lock));

        var result = await _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None);

        result.Status.ShouldBe(PlanApplyStatus.Applied);
        _applied.Verify(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
        Recorded().ConfirmationMethod.ShouldBe(PlanConfirmationDecision.ApprovalMethod);
    }

    [Fact]
    public async Task AnApprovalSpentByAnotherApply_MeansTheConfirmationIsRequiredAgain()
    {
        _service = SummarizingService();
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
        _applied.Setup(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApprovedTakeResult(ApprovedTake.ApprovalGone));

        await Should.ThrowAsync<PlanConfirmationRequiredException>(() => _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None));

    }

    [Fact]
    public async Task ATokenAnotherApplyHoldsWhileAnApprovalIsUsed_IsRefusedAsInProgress()
    {
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
        _applied.Setup(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApprovedTakeResult(ApprovedTake.LockHeld));

        await Should.ThrowAsync<PlanApplyInProgressException>(() => _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None));
    }

    [Fact]
    public async Task TheAssistant_CannotConfirmWithItsOwnFields_ButAnApprovalConfirmsIt()
    {
        var origin = new Mock<ICallerOriginAccessor>();
        origin.SetupGet(o => o.Current).Returns(Squid.Message.Enums.AiAgents.CallerOrigin.Assistant);
        origin.SetupGet(o => o.IsAiAgent).Returns(true);
        _service = SummarizingService(origin.Object);

        await Should.ThrowAsync<PlanConfirmationRequiredException>(() => _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None));

        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
        _applied.Setup(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApprovedTakeResult(ApprovedTake.Taken, Lock));

        (await _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None)).Status.ShouldBe(PlanApplyStatus.Applied);
    }

    // ── A decision only a person can take ───────────────────────────────────

    // What an agent writes into confirmedPlanId, and what its client says a person answered, look the same here: neither counts.
    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, true)]
    public async Task APersonsDecision_RunsOnlyWhenASignedInPersonConfirms_OrThePlanIsApproved(bool isSession, bool namesThePlan, bool isApproved, bool runs)
    {
        var origin = Mock.Of<ICallerOriginAccessor>(o => o.IsInteractiveSession == isSession);
        var person = new PersonBehindCall(origin);
        var personWasThere = false;
        _service = DecidingService(origin, person, () => personWasThere = person.IsThere);

        if (isApproved)
        {
            _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
            _applied.Setup(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApprovedTakeResult(ApprovedTake.Taken, Lock));
        }

        var apply = () => _service.ApplyAsync(Command(ChangeRisk.High, confirmed: namesThePlan), CancellationToken.None);

        if (runs)
        {
            (await apply()).Status.ShouldBe(PlanApplyStatus.Applied);
            personWasThere.ShouldBeTrue("the operation has to find the person who decided");
            person.IsThere.ShouldBe(isSession, "after the plan nobody has decided anything");
            return;
        }

        var refused = await Should.ThrowAsync<PlanConfirmationRequiredException>(apply);

        refused.Confirmation.OnlyInSquid.ShouldBe(!isSession);
        refused.Confirmation.Operations.Single().Details.ShouldBe([Squid.Message.Models.Publishing.BuildPublicValue.DecisionOf("VITE_KEY")], "the person reads what they decide");
        _approvals.Verify(a => a.RecordPendingAsync(It.IsAny<PlanTokenPayload>(), refused.Confirmation, It.IsAny<PlanApprovalRequesterDto>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        personWasThere.ShouldBeFalse();
    }

    // Any other plan is confirmed as before: the operations of one an agent confirmed itself find no person.
    [Fact]
    public async Task APlanConfirmedByItsCaller_HasNoPersonBehindIt()
    {
        var person = new PersonBehindCall(Mock.Of<ICallerOriginAccessor>());
        var personWasThere = true;
        _service = Service(person: person);
        Sends(_ => { personWasThere = person.IsThere; return Created(); });

        (await _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None)).Status.ShouldBe(PlanApplyStatus.Applied);

        personWasThere.ShouldBeFalse();
    }

    private PlanService DecidingService(ICallerOriginAccessor origin, IPersonBehindCall person, Action runs)
    {
        var dryRun = new DryRunScope();
        var protectedEnvironments = new Mock<IProtectedEnvironmentReasons>();
        protectedEnvironments.Setup(p => p.OfOperationAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<IReadOnlyCollection<PlanTargetDto>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        protectedEnvironments.Setup(p => p.OfMessageAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _operations.RemoveRange(1, 2);
        _mediator.Setup(m => m.SendAsync<PublishPackageCommand, PublishPackageResponse>(It.IsAny<PublishPackageCommand>(), It.IsAny<CancellationToken>())).Returns<PublishPackageCommand, CancellationToken>((command, _) =>
        {
            if (dryRun.IsMarked(command)) throw new Squid.Core.Middlewares.DryRun.DryRunHaltException(command.GetType());

            runs();

            return Task.FromResult(new PublishPackageResponse { Data = new PublishPackageResponseData() });
        });

        var binder = new FixedBinder(_ => new BoundOperation(new PublishPackageCommand { SpaceId = 1, ConfirmedPublicNames = ["VITE_KEY"] }, "POST", typeof(PublishPackageResponse), [], []));

        return Service(binder, origin, protectedEnvironments.Object, dryRun, person: person);
    }

    // ── The assistant's writes ──────────────────────────────────────────────

    private static ICallerOriginAccessor AssistantOrigin()
    {
        var origin = new Mock<ICallerOriginAccessor>();
        origin.SetupGet(o => o.Current).Returns(Squid.Message.Enums.AiAgents.CallerOrigin.Assistant);
        origin.SetupGet(o => o.IsAiAgent).Returns(true);

        return origin.Object;
    }

    [Fact]
    public async Task AnAssistantApply_OfALowRiskPlan_StillNeedsAPersonsApproval_AndIsRecordedWithItsRun()
    {
        var run = Guid.NewGuid();
        var accessor = new Mock<Squid.Core.Services.AiAgents.IAssistantRunAccessor>();
        accessor.SetupGet(a => a.Current).Returns(run);
        _service = SummarizingService(AssistantOrigin(), assistantRun: accessor.Object);

        await Should.ThrowAsync<PlanConfirmationRequiredException>(() => _service.ApplyAsync(Command(ChangeRisk.Low), CancellationToken.None));

        _approvals.Verify(a => a.RecordPendingAsync(It.Is<PlanTokenPayload>(t => t.Id == "plan-1"), It.IsAny<PlanConfirmationDto>(), It.IsAny<PlanApprovalRequesterDto>(), run, It.IsAny<CancellationToken>()), Times.Once);
        _applied.Verify(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnAssistantApply_OfAnOperationItMayNotApply_IsRefused_WithoutAskingAnyone()
    {
        _service = SummarizingService(AssistantOrigin(), new Squid.Core.Services.Assistant.Writes.AssistantWritePolicy());

        var refused = await Should.ThrowAsync<Squid.Core.Services.Assistant.Writes.Exceptions.AssistantOperationNotAllowedException>(() => _service.ApplyAsync(Command(ChangeRisk.High, confirmed: true), CancellationToken.None));

        refused.OperationId.ShouldBe("Environment_Create");
        _approvals.Verify(a => a.RecordPendingAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<PlanConfirmationDto>(), It.IsAny<PlanApprovalRequesterDto>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        _mediator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnAssistantApply_OfAnAllowedOperation_InAProtectedEnvironment_IsRefused_EvenWithAnApproval()
    {
        _operations.Clear();
        _operations.Add(new PlanOperationDto { Ref = "d", OperationId = "Deployment_CreateDeployment" });
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
        _service = SummarizingService(AssistantOrigin(), new Squid.Core.Services.Assistant.Writes.AssistantWritePolicy(), [new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 3, EnvironmentName = "Production" }]);

        var refused = await Should.ThrowAsync<Squid.Core.Services.Assistant.Writes.Exceptions.AssistantProtectedEnvironmentException>(() => _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None));

        refused.EnvironmentName.ShouldBe("Production");
        _applied.Verify(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The plan was previewed (and approved) with the second operation's environment unknown: it comes from the first operation's result. Once resolved it is protected, and
    // the assistant may never apply in a protected environment, approval or not: the operation fails with the assistant's own error kind and the plan stops there.
    [Fact]
    public async Task AnAssistantsAllowedOperation_ReachingAProtectedEnvironmentOnlyThroughAResolvedReference_IsRefusedAtRunTime()
    {
        _operations.Clear();
        _operations.Add(new PlanOperationDto { Ref = "a", OperationId = "Deployment_CreateDeployment" });
        _operations.Add(new PlanOperationDto { Ref = "b", OperationId = "Deployment_CreateDeployment" });
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Approved);
        _applied.Setup(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApprovedTakeResult(ApprovedTake.Taken, Lock));
        _service = SummarizingService(AssistantOrigin(), new Squid.Core.Services.Assistant.Writes.AssistantWritePolicy(), messageReasons: [new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 3, EnvironmentName = "Production" }], binder: new FixedBinder(o => o.Ref == "b" ? Bound([new PlanReferenceSite("Name", "a", "/name")]) : Bound()));

        var result = await _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None);

        result.Operations[0].Status.ShouldBe(PlanOperationStatus.Applied);
        result.Operations[1].Status.ShouldBe(PlanOperationStatus.Failed);
        result.Operations[1].Errors.ShouldHaveSingleItem().Code.ShouldBe(Squid.Core.Services.Assistant.Writes.Exceptions.AssistantProtectedEnvironmentException.ErrorKind);
        _mediator.Verify(m => m.SendAsync<CreateEnvironmentCommand, CreateEnvironmentResponse>(It.IsAny<CreateEnvironmentCommand>(), It.IsAny<CancellationToken>()), Times.Exactly(3), "the two dry runs and the first operation reach the pipe; the refused operation does not");
    }

    [Fact]
    public async Task AResumedPlan_WhoseApprovalWasConsumed_IsConfirmed_AndTheApprovalIsNotConsumedAgain()
    {
        Sends(_ => Created());
        _applied.Setup(a => a.FindAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AppliedPlan([], new HashSet<int>()));
        _applied.Setup(a => a.TryResumeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(Lock);
        _approvals.Setup(a => a.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(PlanApprovalStatus.Consumed);

        var result = await _service.ApplyAsync(Command(ChangeRisk.High), CancellationToken.None);

        result.Status.ShouldBe(PlanApplyStatus.Applied);
        _applied.Verify(a => a.TryTakeApprovedAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
        _applied.Verify(a => a.TryResumeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Secrets ─────────────────────────────────────────────────────────────

    private const string EnteredValue = "the-value-a-person-entered-42";

    // The backstop: a binder that drops the flag a secret depends on (the first spelling checked, another bound) would store the value in clear.
    [Theory]
    [InlineData(true, PlanOperationStatus.Applied)]
    [InlineData(false, PlanOperationStatus.Failed)]
    public async Task ASecretThatWouldBindIntoAFieldThatIsNotSecret_FailsItsOperation_AndIsNeverSent(bool flagBinds, PlanOperationStatus expected)
    {
        UsesSecretVariable();
        _service = Service(new FixedBinder(o => BoundVariables(o, flagBinds)));
        _mediator.Setup(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UpdateVariableSetResponse { Data = new UpdateVariableSetResponseData() });

        var result = await _service.ApplyAsync(Command(), CancellationToken.None);

        result.Operations.Single().Status.ShouldBe(expected);

        if (expected != PlanOperationStatus.Failed) return;

        result.Operations.Single().Errors.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.SecretNotAllowed);
        JsonSerializer.Serialize(result).ShouldNotContain(EnteredValue);
        _mediator.Verify(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A failure that quotes what it was sent (a parser naming the text it could not read) never brings the secret back, whole or in part.
    [Fact]
    public async Task AFailureQuotingTheSecret_IsScrubbed_InTheResult()
    {
        UsesSecretVariable();
        _service = Service(new FixedBinder(o => BoundVariables(o, true)));
        _mediator.Setup(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException($"cannot read '{EnteredValue}' (near '{EnteredValue[5..14]}')"));

        var result = await _service.ApplyAsync(Command(), CancellationToken.None);
        var message = result.Operations.Single().Errors.ShouldHaveSingleItem().Message;

        message.ShouldBe("cannot read '***' (near '***')");
    }

    // The answer says nothing of what the database said; the log has all of it, but for the secret a person entered.
    [Fact]
    public async Task AFault_IsToldInSquidsWords_AndIsWholeInTheLog_WithoutTheSecret()
    {
        var events = new List<LogEvent>();
        var original = Log.Logger;

        UsesSecretVariable();
        _service = Service(new FixedBinder(o => BoundVariables(o, true)), faults: new SquidFaultReader());
        _mediator.Setup(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateException("could not save", new PostgresException($"ix_secret_name refused {EnteredValue}", "ERROR", "ERROR", "23505")));

        try
        {
            Log.Logger = new LoggerConfiguration().WriteTo.Sink(new ListSink(events)).CreateLogger();

            var result = await _service.ApplyAsync(Command(), CancellationToken.None);

            result.Operations.Single().Errors.ShouldHaveSingleItem().Message.ShouldBe("Something with the same name or key already exists. Squid's log says more.");
        }
        finally
        {
            Log.Logger = original;
        }

        var line = events.Single(e => e.Level == LogEventLevel.Error).RenderMessage();

        line.ShouldContain("ix_secret_name refused ***");
        line.ShouldNotContain(EnteredValue);
    }

    private sealed class ListSink(List<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Add(logEvent);
    }

    // Checked before the token is taken: a slot that expired or was used since the preview stops the whole plan, so nothing partly applies.
    [Fact]
    public async Task ASlotNoLongerUsable_RefusesTheWholeApply_BeforeTheTokenIsTaken()
    {
        UsesSecretVariable(usable: false);
        _service = Service(new FixedBinder(o => BoundVariables(o, true)));

        var refused = await Should.ThrowAsync<PlanOperationRejectedException>(() => _service.ApplyAsync(Command(), CancellationToken.None));

        refused.Issues.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.SecretSlotUnavailable);
        _applied.Verify(a => a.TryTakeAsync(It.IsAny<PlanTokenPayload>(), It.IsAny<IReadOnlyList<StampedResource>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mediator.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, 1)] // every operation applied: nothing left to resume, the values go
    [InlineData(true, 0)]  // one failed: the plan may be resumed, the values stay until they expire
    public async Task TheValuesAPlanUsed_AreClearedOnceItApplied(bool fails, int released)
    {
        Sends(_ => fails ? throw new InvalidOperationException("refused") : Created());

        await _service.ApplyAsync(Command(), CancellationToken.None);

        _secrets.Verify(s => s.ReleaseAsync("plan-1", CancellationToken.None), Times.Exactly(released));
    }

    // A service that can build the summary a refused High plan shows: the operation is dry-run through the pipe and halted before its handler.
    private PlanService SummarizingService(ICallerOriginAccessor origin = null, Squid.Core.Services.Assistant.Writes.IAssistantWritePolicy assistantWrites = null, IReadOnlyList<PlanRiskReasonDto> reasons = null, Squid.Core.Services.AiAgents.IAssistantRunAccessor assistantRun = null, IReadOnlyList<PlanRiskReasonDto> messageReasons = null, IOperationBinder binder = null)
    {
        var dryRun = new DryRunScope();
        var protectedEnvironments = new Mock<IProtectedEnvironmentReasons>();
        protectedEnvironments.Setup(p => p.OfOperationAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<IReadOnlyCollection<PlanTargetDto>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(reasons?.ToList() ?? []);
        protectedEnvironments.Setup(p => p.OfMessageAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(messageReasons?.ToList() ?? []);
        Sends(command => dryRun.IsMarked(command) ? throw new Squid.Core.Middlewares.DryRun.DryRunHaltException(command.GetType()) : Created());

        return Service(binder, origin, protectedEnvironments.Object, dryRun, assistantWrites, assistantRun);
    }

    private void UsesSecretVariable(bool usable = true)
    {
        _operations.Clear();
        _operations.Add(new PlanOperationDto { Ref = "vars", OperationId = "VariableSet_UpdateVariableSet", Body = JsonDocument.Parse("""{"id":5,"variables":[{"name":"DbPassword","value":{"$secret":"slot-1"},"isSensitive":true}]}""").RootElement.Clone() });
        _secrets.Setup(s => s.IsUsableAsync(It.IsAny<PlanSecretSite>(), It.IsAny<Squid.Message.Models.Secrets.SecretSlotUse>(), It.IsAny<CancellationToken>())).ReturnsAsync(usable);
        _secrets.Setup(s => s.ValueOfAsync(It.IsAny<PlanSecretSite>(), It.IsAny<Squid.Message.Models.Secrets.SecretSlotUse>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(EnteredValue);
    }

    private static BoundOperation BoundVariables(PlanOperationDto operation, bool flagBinds)
    {
        var command = operation.Body!.Value.Deserialize<UpdateVariableSetCommand>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        foreach (var variable in command.Variables) variable.IsSensitive = flagBinds;

        command.SpaceId = 1;

        return new BoundOperation(command, "PUT", typeof(UpdateVariableSetResponse), [], []);
    }

    // ── Fixture ─────────────────────────────────────────────────────────────

    private void Sends(params Func<CreateEnvironmentCommand, CreateEnvironmentResponse>[] answers)
    {
        var call = 0;

        _mediator.Setup(m => m.SendAsync<CreateEnvironmentCommand, CreateEnvironmentResponse>(It.IsAny<CreateEnvironmentCommand>(), It.IsAny<CancellationToken>())).Returns<CreateEnvironmentCommand, CancellationToken>((command, _) => Task.FromResult(answers[Math.Min(call++, answers.Length - 1)](command)));
    }

    private static CreateEnvironmentResponse Created() => new() { Data = new CreateEnvironmentResponseData() };

    private string RecordedStatus() => Recorded().Status;

    private PlanAppliedEventReferences Recorded() => _events.Invocations.Select(i => i.Arguments[0]).OfType<RecordEventRequest>().Select(r => (PlanAppliedEventReferences)r.References).ShouldHaveSingleItem();

    private ApplyPlanCommand Command(ChangeRisk risk = ChangeRisk.Low, bool confirmed = false) => new() { SpaceId = 1, Operations = _operations, Token = _tokens.Issue(Payload(risk)), ConfirmedPlanId = confirmed ? "plan-1" : null, ConfirmationMethod = confirmed ? "harness-prompt" : null };

    private PlanTokenPayload Payload(ChangeRisk risk = ChangeRisk.Low) => new() { Id = "plan-1", UserId = UserId, SpaceId = 1, RequestHash = _requestHash.Of(1, _operations), StateFingerprint = StateFingerprint.Of([]), Risk = risk, RequiresConfirmation = risk == ChangeRisk.High, Operations = _operations.Count, IssuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() };

    private static PlanOperationDto Operation(string reference) => new() { Ref = reference, OperationId = "Environment_Create", Body = JsonSerializer.SerializeToElement(new { name = reference }) };

    private static BoundOperation Bound(IReadOnlyList<PlanReferenceSite> references = null) => new(new CreateEnvironmentCommand { Name = "x", SpaceId = 1 }, "POST", typeof(CreateEnvironmentResponse), [], references ?? []);

    private PlanService Service(IOperationBinder binder = null, ICallerOriginAccessor origin = null, IProtectedEnvironmentReasons protectedEnvironments = null, IDryRunScope dryRun = null, Squid.Core.Services.Assistant.Writes.IAssistantWritePolicy assistantWrites = null, Squid.Core.Services.AiAgents.IAssistantRunAccessor assistantRun = null, Squid.Core.Services.Errors.IFaultReader faults = null, Squid.Core.Services.Plans.Approvals.IPersonBehindCall person = null)
    {
        var user = new Mock<ICurrentUser>();
        var provenance = new Mock<IRequestProvenanceAccessor>();

        user.Setup(u => u.Id).Returns(UserId);
        provenance.Setup(p => p.Current).Returns(new RequestProvenance(Squid.Message.Enums.Events.EventIdentityEstablishedWith.SessionCookie, null, null));

        return new PlanService(binder ?? new FixedBinder(_ => Bound()), _mediator.Object, dryRun ?? new DryRunScope(), new HttpAgentCallContext(), Mock.Of<IResourceScopeResolverRegistry>(), Mock.Of<IAuthorizationService>(), user.Object, provenance.Object, origin ?? Mock.Of<ICallerOriginAccessor>(), _stamps.Object, _requestHash, _tokens, new PlanSetting(), [], protectedEnvironments ?? Mock.Of<IProtectedEnvironmentReasons>(), _applied.Object, Mock.Of<IRepository>(), _unitOfWork.Object, _events.Object, _secrets.Object, _gate.Object, _approvals.Object, Mock.Of<Squid.Core.Services.Plans.Approvals.IPlanApprovalRequesters>(), person ?? Mock.Of<Squid.Core.Services.Plans.Approvals.IPersonBehindCall>(), assistantRun ?? Mock.Of<Squid.Core.Services.AiAgents.IAssistantRunAccessor>(), assistantWrites ?? Mock.Of<Squid.Core.Services.Assistant.Writes.IAssistantWritePolicy>(), faults ?? Mock.Of<Squid.Core.Services.Errors.IFaultReader>());
    }

    private static JwtSymmetricKeySetting JwtKey() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "plan-apply-run-tests" }).Build());

    private sealed class FixedBinder(Func<PlanOperationDto, BoundOperation> bind) : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation) => bind(operation);
    }
}
