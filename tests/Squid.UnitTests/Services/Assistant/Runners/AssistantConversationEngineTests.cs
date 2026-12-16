using System.Linq;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Assistant;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Services.Assistant.Conversations;

/// <summary>The engine of a conversation: chosen when it starts, checked again at every message, and never the other person's computer.</summary>
public class AssistantConversationEngineTests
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

    private readonly Guid _runnerId = Guid.NewGuid();

    public AssistantConversationEngineTests()
    {
        _origin.Setup(o => o.IsInteractiveSession).Returns(true);
        _user.Setup(u => u.Id).Returns(UserId);
        _membership.Setup(m => m.IsMemberAsync(UserId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _policies.Setup(p => p.GetAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { SpaceId = 7, AgentAccess = AgentAccess.Enabled });
        _store.Setup(s => s.CreateAsync(UserId, 7, It.IsAny<string>(), It.IsAny<AssistantEngineSelection>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantConversationDto { Id = Guid.NewGuid(), SpaceId = 7 });
        _store.Setup(s => s.SendAsync(It.IsAny<Guid>(), UserId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantMessageSentDto());
        BuiltinOn(false);
        AllowLocal(true);
        Runner(ready: true);
    }

    private void BuiltinOn(bool on) => _settings.SaveAsync(new AssistantModelSettings { Enabled = on }, CancellationToken.None).GetAwaiter().GetResult();

    private void AllowLocal(bool allowed) => _status.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(false, AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { AllowLocalEngines = allowed }), false));

    private void Runner(bool ready = true, int owner = UserId, bool revoked = false) => _runners.Setup(r => r.FindAsync(_runnerId, It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantRunnerRecord(_runnerId, owner, "Mars's MacBook", "darwin-arm64", "0.1.0", "h", AssistantRunnerHarnesses.Serialize([new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Ready = ready, Problem = ready ? null : "not signed in" }]), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, revoked ? DateTimeOffset.UtcNow : null, !revoked));

    private AssistantConversationService Service() => new(_store.Object, _settings, _policies.Object, _membership.Object, _origin.Object, _user.Object, _wake.Object, _runnerWake.Object, _runners.Object, _status.Object);

    private CreateAssistantConversationCommand Create(AssistantEngineRequestDto engine) => new() { SpaceId = 7, Engine = engine };

    private AssistantEngineRequestDto Local(string harness = "antigravity", Guid? runner = null) => new() { Kind = "local", RunnerId = runner ?? _runnerId, Harness = harness };

    [Fact]
    public async Task WithNoEngine_ItIsTheBuiltInOne_WhichNeedsTheBuiltInAssistantOn()
    {
        await Should.ThrowAsync<Squid.Core.Services.Assistant.Conversations.Exceptions.AssistantNotEnabledException>(() => Service().CreateAsync(Create(null), CancellationToken.None));

        BuiltinOn(true);

        await Service().CreateAsync(Create(null), CancellationToken.None);

        _store.Verify(s => s.CreateAsync(UserId, 7, null, AssistantEngineSelection.Builtin, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ABuiltInEngineRequest_IsTheSame_AndTakesNoComputer()
    {
        BuiltinOn(true);

        await Service().CreateAsync(Create(new AssistantEngineRequestDto { Kind = "builtin" }), CancellationToken.None);
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(new AssistantEngineRequestDto { Kind = "builtin", RunnerId = _runnerId }), CancellationToken.None));
    }

    [Fact]
    public async Task ALocalEngine_NeedsNoBuiltInAssistant_AndIsStoredWithTheComputerAndTheHarness()
    {
        await Service().CreateAsync(Create(Local()), CancellationToken.None);

        _store.Verify(s => s.CreateAsync(UserId, 7, null, new AssistantEngineSelection("local", _runnerId, "antigravity"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ALocalEngine_IsRefused_WhenAdministratorsSwitchedMyComputerOff()
    {
        AllowLocal(false);

        await Should.ThrowAsync<AssistantLocalEnginesDisabledException>(() => Service().CreateAsync(Create(Local()), CancellationToken.None));
    }

    [Fact]
    public async Task AnotherPersonsComputer_ARevokedOne_AndOneThatIsNotThere_AreTheSameRefusal()
    {
        Runner(owner: 99);
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(Local()), CancellationToken.None));

        Runner(revoked: true);
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(Local()), CancellationToken.None));

        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(Local(runner: Guid.NewGuid())), CancellationToken.None));
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(new AssistantEngineRequestDto { Kind = "local", Harness = "antigravity" }), CancellationToken.None));
        _store.Verify(s => s.CreateAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<AssistantEngineSelection>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AHarnessThatIsNotThere_OrNotReady_IsRefused_WithWhy()
    {
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(Local("claude-code")), CancellationToken.None));

        Runner(ready: false);

        (await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(Local()), CancellationToken.None))).Message.ShouldContain("not signed in");
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("")]
    public async Task AnEngineThatIsNoKind_IsRefused(string kind)
    {
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().CreateAsync(Create(new AssistantEngineRequestDto { Kind = kind }), CancellationToken.None));
    }

    private AssistantConversationDto OwnLocal() => new() { Id = Guid.NewGuid(), SpaceId = 7, Engine = new AssistantEngineDto { Kind = "local", RunnerId = _runnerId, Harness = "antigravity" } };

    [Fact]
    public async Task AMessageToALocalConversation_NeedsNoBuiltInAssistant_AndWakesThatComputer_NotTheServersWorker()
    {
        var conversation = OwnLocal();

        _store.Setup(s => s.FindAsync(conversation.Id, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(conversation);

        await Service().SendAsync(new SendAssistantMessageCommand { ConversationId = conversation.Id, Text = "hi" }, CancellationToken.None);

        _runnerWake.Verify(w => w.Signal(_runnerId), Times.Once);
        _wake.Verify(w => w.Signal(), Times.Never);
    }

    [Fact]
    public async Task AMessageToALocalConversation_IsRefused_WhenMyComputerIsOff_OrTheComputerWasRemoved()
    {
        var conversation = OwnLocal();

        _store.Setup(s => s.FindAsync(conversation.Id, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(conversation);

        AllowLocal(false);
        await Should.ThrowAsync<AssistantLocalEnginesDisabledException>(() => Service().SendAsync(new SendAssistantMessageCommand { ConversationId = conversation.Id, Text = "hi" }, CancellationToken.None));

        AllowLocal(true);
        Runner(revoked: true);
        await Should.ThrowAsync<AssistantEngineInvalidException>(() => Service().SendAsync(new SendAssistantMessageCommand { ConversationId = conversation.Id, Text = "hi" }, CancellationToken.None));

        _store.Verify(s => s.SendAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _runnerWake.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AMessageToABuiltInConversation_StillNeedsTheBuiltInAssistant_AndWakesTheServersWorker()
    {
        var conversation = new AssistantConversationDto { Id = Guid.NewGuid(), SpaceId = 7 };

        _store.Setup(s => s.FindAsync(conversation.Id, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(conversation);

        await Should.ThrowAsync<Squid.Core.Services.Assistant.Conversations.Exceptions.AssistantNotEnabledException>(() => Service().SendAsync(new SendAssistantMessageCommand { ConversationId = conversation.Id, Text = "hi" }, CancellationToken.None));

        BuiltinOn(true);

        await Service().SendAsync(new SendAssistantMessageCommand { ConversationId = conversation.Id, Text = "hi" }, CancellationToken.None);

        _wake.Verify(w => w.Signal(), Times.Once);
        _runnerWake.VerifyNoOtherCalls();
    }
}
