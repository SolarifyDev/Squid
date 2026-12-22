using System.Linq;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Assistant;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Services.Assistant.Conversations;

public class AssistantConversationServiceTests
{
    private const int UserId = 42;

    private readonly Mock<IAssistantConversationStore> _store = new();
    private readonly Mock<ISpaceAgentPolicyService> _policies = new();
    private readonly Mock<ISpaceMembershipResolver> _membership = new();
    private readonly Mock<ICallerOriginAccessor> _origin = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Mock<IAssistantRunWake> _wake = new();
    private readonly Mock<IAssistantRunnerWake> _runnerWake = new();
    private readonly Mock<IAssistantRunnerStore> _runners = new();
    private readonly Mock<IAssistantModelStatusReader> _status = new();
    private readonly FakeAssistantModelDataProvider _settings = new();

    private readonly AssistantConversationDto _own = new() { Id = Guid.NewGuid(), SpaceId = 7, Title = "t" };

    public AssistantConversationServiceTests()
    {
        _origin.Setup(o => o.IsInteractiveSession).Returns(true);
        _user.Setup(u => u.Id).Returns(UserId);
        _membership.Setup(m => m.IsMemberAsync(UserId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _policies.Setup(p => p.GetAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { SpaceId = 7, AgentAccess = AgentAccess.ReadOnly });
        _store.Setup(s => s.FindAsync(_own.Id, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(_own);
        _store.Setup(s => s.CreateAsync(UserId, 7, It.IsAny<string>(), It.IsAny<AssistantEngineSelection>(), It.IsAny<CancellationToken>())).ReturnsAsync(_own);
        _status.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(false, AssistantModelOptionCatalog.Resolve(null), false));
        _store.Setup(s => s.SendAsync(_own.Id, UserId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantMessageSentDto());

        Enable(true);
    }

    private void Enable(bool enabled) => _settings.SaveAsync(new AssistantModelSettings { Enabled = enabled }, CancellationToken.None).GetAwaiter().GetResult();

    private AssistantConversationService Service() => new(_store.Object, _settings, _policies.Object, _membership.Object, _origin.Object, _user.Object, _wake.Object, _runnerWake.Object, _runners.Object, _status.Object);

    private static CreateAssistantConversationCommand Create(int? space = 7) => new() { SpaceId = space, Title = " My chat " };

    private SendAssistantMessageCommand Send(string text = " what environments exist ") => new() { ConversationId = _own.Id, Text = text };

    [Fact]
    public async Task ASentMessage_WakesThisReplicasWorker_SoItsRunDoesNotWaitForTheIdlePolling()
    {
        await Service().SendAsync(Send(), CancellationToken.None);

        _wake.Verify(w => w.Signal(), Times.Once);
    }

    [Fact]
    public async Task AMessageTheStoreRefuses_WakesNothing()
    {
        _store.Setup(s => s.SendAsync(_own.Id, UserId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new AssistantTooManyRunsException(10));

        await Should.ThrowAsync<AssistantTooManyRunsException>(() => Service().SendAsync(Send(), CancellationToken.None));

        _wake.Verify(w => w.Signal(), Times.Never);
    }

    [Fact]
    public async Task Create_StartsAConversationOfTheCaller_InAMemberSpaceWhereAgentsAreNotDisabled_WithATrimmedTitle()
    {
        await Service().CreateAsync(Create(), CancellationToken.None);

        _store.Verify(s => s.CreateAsync(UserId, 7, "My chat", AssistantEngineSelection.Builtin, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task List_AsksTheStoreForTheCallersConversationsOfTheRequestedSpace_WithAClampedPage()
    {
        _store.Setup(s => s.ListAsync(UserId, 7, 4, PagedRequest.MaxTake, It.IsAny<CancellationToken>())).ReturnsAsync(new PagedResult<AssistantConversationDto> { TotalCount = 9 });

        var page = await Service().ListAsync(new ListAssistantConversationsRequest { SpaceId = 7, Skip = 4, Take = 100000 }, CancellationToken.None);

        page.TotalCount.ShouldBe(9);
    }

    [Fact]
    public async Task List_WithNoSpace_Throws_AndAsksTheStoreForNothing()
    {
        await Should.ThrowAsync<AssistantSpaceRequiredException>(() => Service().ListAsync(new ListAssistantConversationsRequest(), CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EveryStartSendAndCancel_NeedsAnInteractivePerson_AndTouchesNothingOtherwise()
    {
        _origin.Setup(o => o.IsInteractiveSession).Returns(false);

        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().CreateAsync(Create(), CancellationToken.None));
        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().SendAsync(Send(), CancellationToken.None));
        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().CancelAsync(new CancelAssistantRunCommand { ConversationId = _own.Id, RunId = Guid.NewGuid() }, CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WithTheAssistantSwitchedOff_NothingStarts_AndNothingIsSent()
    {
        Enable(false);

        await Should.ThrowAsync<AssistantNotEnabledException>(() => Service().CreateAsync(Create(), CancellationToken.None));
        await Should.ThrowAsync<AssistantNotEnabledException>(() => Service().SendAsync(Send(), CancellationToken.None));
        _store.Verify(s => s.SendAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASpaceTheCallerIsNotAMemberOf_IsRefused()
    {
        await Should.ThrowAsync<AssistantSpaceNotAccessibleException>(() => Service().CreateAsync(Create(9), CancellationToken.None));
    }

    [Fact]
    public async Task ASpaceThatDisablesAiAgents_IsRefused_ForStartingAndForSending()
    {
        _policies.Setup(p => p.GetAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { SpaceId = 7, AgentAccess = AgentAccess.Disabled });

        await Should.ThrowAsync<AssistantSpaceDisabledException>(() => Service().CreateAsync(Create(), CancellationToken.None));
        await Should.ThrowAsync<AssistantSpaceDisabledException>(() => Service().SendAsync(Send(), CancellationToken.None));
    }

    [Fact]
    public async Task AReadOnlySpace_IsAllowed_TheAssistantOnlyReadsInThisVersion()
    {
        await Service().SendAsync(Send(), CancellationToken.None);

        _store.Verify(s => s.SendAsync(_own.Id, UserId, "what environments exist", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACreateWithoutASpace_IsRefused()
    {
        await Should.ThrowAsync<AssistantSpaceRequiredException>(() => Service().CreateAsync(Create(null), CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AnEmptyMessage_IsRefused(string text)
    {
        await Should.ThrowAsync<AssistantMessageInvalidException>(() => Service().SendAsync(Send(text), CancellationToken.None));
    }

    [Fact]
    public async Task ATooLongMessage_IsRefused()
    {
        await Should.ThrowAsync<AssistantMessageInvalidException>(() => Service().SendAsync(Send(new string('x', AssistantConversationService.MaxMessageLength + 1)), CancellationToken.None));
    }

    [Fact]
    public async Task AConversationThatIsNotTheCallers_IsNotFound_ForEveryRead_AndForSend()
    {
        var foreign = Guid.NewGuid();

        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Service().GetAsync(foreign, CancellationToken.None));
        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Service().GetRunAsync(foreign, Guid.NewGuid(), CancellationToken.None));
        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Service().SendAsync(new SendAssistantMessageCommand { ConversationId = foreign, Text = "hi" }, CancellationToken.None));
    }

    [Fact]
    public async Task ACancelOfARunThatIsNotInTheCallersConversation_IsNotFound()
    {
        await Should.ThrowAsync<AssistantRunNotFoundException>(() => Service().CancelAsync(new CancelAssistantRunCommand { ConversationId = Guid.NewGuid(), RunId = Guid.NewGuid() }, CancellationToken.None));
    }

    [Fact]
    public async Task Get_AnswersTheConversationWithItsMessagesAndItsActiveRun()
    {
        var run = new AssistantRunDto { Id = Guid.NewGuid() };

        _store.Setup(s => s.ListMessagesAsync(_own.Id, It.IsAny<CancellationToken>())).ReturnsAsync([new AssistantMessageDto { Seq = 1, Role = "user", Text = "hi" }]);
        _store.Setup(s => s.FindActiveRunAsync(_own.Id, It.IsAny<CancellationToken>())).ReturnsAsync(run);

        var detail = await Service().GetAsync(_own.Id, CancellationToken.None);

        detail.Messages.Single().Text.ShouldBe("hi");
        detail.ActiveRun.ShouldBe(run);
        detail.SpaceId.ShouldBe(7);
    }

    [Fact]
    public async Task Get_AnswersTheLatestRunWhateverItsStatus_BesideTheActiveOne()
    {
        var last = new AssistantRunDto { Id = Guid.NewGuid(), Status = AssistantRunStatus.Failed, ErrorKind = AssistantRunErrorKind.ModelUnauthorized };

        _store.Setup(s => s.FindLastRunAsync(_own.Id, It.IsAny<CancellationToken>())).ReturnsAsync(last);

        var detail = await Service().GetAsync(_own.Id, CancellationToken.None);

        detail.LastRun.ShouldBe(last);
        detail.ActiveRun.ShouldBeNull();
    }

    [Fact]
    public async Task Get_OfAConversationThatNeverRan_AnswersNoLastRun()
    {
        (await Service().GetAsync(_own.Id, CancellationToken.None)).LastRun.ShouldBeNull();
    }

    // ── The space of the conversation ───────────────────────────────────────

    private void LoseTheSpace() => _membership.Setup(m => m.IsMemberAsync(UserId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(false);

    [Fact]
    public async Task AnOwnerWhoLostTheirSpace_FindsTheConversationNotFound_ToRead_Send_AndCancel()
    {
        LoseTheSpace();

        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Service().GetAsync(_own.Id, CancellationToken.None));
        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Service().GetRunAsync(_own.Id, Guid.NewGuid(), CancellationToken.None));
        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => Service().SendAsync(Send(), CancellationToken.None));
        await Should.ThrowAsync<AssistantRunNotFoundException>(() => Service().CancelAsync(new CancelAssistantRunCommand { ConversationId = _own.Id, RunId = Guid.NewGuid() }, CancellationToken.None));

        _store.Verify(s => s.ListMessagesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.SendAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.CancelAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Deleting ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Delete_AsksTheStoreToRemoveTheCallersConversation()
    {
        await Service().DeleteAsync(new DeleteAssistantConversationCommand { ConversationId = _own.Id }, CancellationToken.None);

        _store.Verify(s => s.DeleteAsync(_own.Id, UserId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_IsStillAllowed_WhenTheOwnerLostTheirSpace_ItIsTheirOwnData()
    {
        LoseTheSpace();

        await Service().DeleteAsync(new DeleteAssistantConversationCommand { ConversationId = _own.Id }, CancellationToken.None);

        _store.Verify(s => s.DeleteAsync(_own.Id, UserId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_WithNoPersonSignedIn_Throws_AndTouchesNothing()
    {
        _user.Setup(u => u.Id).Returns((int?)null);

        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().DeleteAsync(new DeleteAssistantConversationCommand { ConversationId = _own.Id }, CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }
}
