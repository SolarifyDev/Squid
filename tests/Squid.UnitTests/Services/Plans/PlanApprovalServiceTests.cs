using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Validators.Plans;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;
using Squid.Message.Response;

namespace Squid.UnitTests.Services.Plans;

/// <summary>What a person may do with a plan waiting for their approval, with the store faked: who may, and why a decision is refused.</summary>
public class PlanApprovalServiceTests
{
    private const int UserId = 7;

    private readonly Mock<IPlanApprovals> _store = new();
    private readonly Mock<ICallerOriginAccessor> _origin = new();
    private readonly Mock<ICurrentUser> _user = new();

    public PlanApprovalServiceTests()
    {
        _origin.SetupGet(o => o.IsInteractiveSession).Returns(true);
        _user.SetupGet(u => u.Id).Returns(UserId);
        _store.Setup(s => s.GetAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(new PlanApprovalDto { PlanId = "plan-1", Status = PlanApprovalStatus.Approved });
    }

    [Theory]
    [InlineData(PlanApprovalStatus.Approved)]
    [InlineData(PlanApprovalStatus.Rejected)]
    public async Task ADecision_IsAnAtomicCompareAndSet_ForTheCallersOwnPlan(PlanApprovalStatus decision)
    {
        _store.Setup(s => s.DecideAsync("plan-1", UserId, decision, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var approval = decision == PlanApprovalStatus.Approved ? await Service().ApproveAsync("plan-1", CancellationToken.None) : await Service().RejectAsync("plan-1", CancellationToken.None);

        approval.PlanId.ShouldBe("plan-1");
        _store.Verify(s => s.DecideAsync("plan-1", UserId, decision, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EveryOperation_RefusesACallerWhoIsNotAnInteractiveSession_BeforeTouchingTheStore()
    {
        _origin.SetupGet(o => o.IsInteractiveSession).Returns(false);

        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().ApproveAsync("plan-1", CancellationToken.None));
        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().RejectAsync("plan-1", CancellationToken.None));
        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().ListPendingAsync(1, new ListPendingPlanApprovalsRequest(), CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnInteractiveSessionWithoutAUser_IsRefused()
    {
        _user.SetupGet(u => u.Id).Returns((int?)null);

        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().ApproveAsync("plan-1", CancellationToken.None));
    }

    [Theory]
    [InlineData(null, typeof(PlanApprovalNotFoundException))]                      // missing, purged or another person's: never told apart
    [InlineData(PlanApprovalStatus.Approved, typeof(PlanApprovalAlreadyDecidedException))]
    [InlineData(PlanApprovalStatus.Rejected, typeof(PlanApprovalAlreadyDecidedException))]
    [InlineData(PlanApprovalStatus.Consumed, typeof(PlanApprovalAlreadyDecidedException))]
    [InlineData(PlanApprovalStatus.Pending, typeof(PlanApprovalExpiredException))]  // still pending, yet not decidable: its token expired
    public async Task ADecisionTheStoreRefuses_IsExplainedByWhatIsStored(PlanApprovalStatus? stored, Type expected)
    {
        _store.Setup(s => s.DecideAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<PlanApprovalStatus>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _store.Setup(s => s.FindAsync("plan-1", UserId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        var refused = await Should.ThrowAsync<Exception>(() => Service().ApproveAsync("plan-1", CancellationToken.None));

        refused.GetType().ShouldBe(expected);
    }

    [Fact]
    public async Task ListPending_AsksForTheCallersOwnPlansInTheSpace_AndKeepsThePageAndTotal()
    {
        var page = new ListPendingPlanApprovalsRequest { Skip = 10, Take = 5 };

        _store.Setup(s => s.ListPendingAsync(UserId, 3, page, It.IsAny<CancellationToken>())).ReturnsAsync(new PagedResult<PlanApprovalDto> { Items = [new PlanApprovalDto { PlanId = "plan-1" }], TotalCount = 11 });

        var result = await Service().ListPendingAsync(3, page, CancellationToken.None);

        result.Items.ShouldHaveSingleItem().PlanId.ShouldBe("plan-1");
        result.TotalCount.ShouldBe(11);
    }

    [Fact]
    public void TheCommands_NeedAPlanId()
    {
        new ApprovePlanCommandValidator().Validate(new ApprovePlanCommand { PlanId = "" }).IsValid.ShouldBeFalse();
        new ApprovePlanCommandValidator().Validate(new ApprovePlanCommand { PlanId = new string('x', 65) }).IsValid.ShouldBeFalse();
        new ApprovePlanCommandValidator().Validate(new ApprovePlanCommand { PlanId = "plan-1" }).IsValid.ShouldBeTrue();
        new RejectPlanCommandValidator().Validate(new RejectPlanCommand { PlanId = null }).IsValid.ShouldBeFalse();
        new RejectPlanCommandValidator().Validate(new RejectPlanCommand { PlanId = "plan-1" }).IsValid.ShouldBeTrue();
    }

    private PlanApprovalService Service() => new(_store.Object, _origin.Object, _user.Object);
}
