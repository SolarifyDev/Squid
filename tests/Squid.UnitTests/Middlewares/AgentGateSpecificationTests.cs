using Mediator.Net.Contracts;
using Squid.Core.Middlewares.AgentGate;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Middlewares;

public class AgentGateSpecificationTests
{
    private readonly HttpAgentCallContext _callContext = new();
    private readonly Mock<ICallerOriginAccessor> _caller = new();
    private readonly Mock<IAgentRiskGate> _riskGate = new();
    private readonly AgentGateSpecification<IReceiveContext<IMessage>> _step;

    public AgentGateSpecificationTests()
    {
        _step = new AgentGateSpecification<IReceiveContext<IMessage>>(_callContext, _caller.Object, _riskGate.Object);
    }

    public enum Caller
    {
        Person,
        PersonWithApiKey,
        AiAgent
    }

    [Theory]
    [InlineData(Caller.Person, typeof(PlainCommand), null)]
    [InlineData(Caller.PersonWithApiKey, typeof(PlainCommand), null)]
    [InlineData(Caller.AiAgent, typeof(PlainCommand), null)]
    [InlineData(Caller.Person, typeof(HumanOnlyCommand), null)]
    [InlineData(Caller.PersonWithApiKey, typeof(HumanOnlyCommand), null)]
    [InlineData(Caller.AiAgent, typeof(HumanOnlyCommand), typeof(HumanOnlyOperationException))]
    [InlineData(Caller.Person, typeof(InteractiveOnlyCommand), null)]
    [InlineData(Caller.PersonWithApiKey, typeof(InteractiveOnlyCommand), typeof(InteractiveSessionRequiredException))]
    [InlineData(Caller.AiAgent, typeof(InteractiveOnlyCommand), typeof(InteractiveSessionRequiredException))]
    [InlineData(Caller.Person, typeof(HumanAndInteractiveOnlyCommand), null)]
    [InlineData(Caller.PersonWithApiKey, typeof(HumanAndInteractiveOnlyCommand), typeof(InteractiveSessionRequiredException))]
    [InlineData(Caller.AiAgent, typeof(HumanAndInteractiveOnlyCommand), typeof(HumanOnlyOperationException))]
    public async Task SubmittedMessage_IsRefusedOnlyWhenItsDeclarationExcludesTheCaller(Caller caller, Type messageType, Type refusal)
    {
        CallAs(caller);

        var context = Context((IMessage)Activator.CreateInstance(messageType));

        var thrown = await Record.ExceptionAsync(() => _step.BeforeExecute(context, CancellationToken.None));

        (thrown?.GetType()).ShouldBe(refusal);
    }

    [Fact]
    public async Task Refusal_NamesTheMessage_ButTellsTheCallerNothingInternal()
    {
        CallAs(Caller.AiAgent);

        var refused = await Should.ThrowAsync<HumanOnlyOperationException>(() => _step.BeforeExecute(Context(new HumanOnlyCommand()), CancellationToken.None));

        refused.MessageType.ShouldBe(nameof(HumanOnlyCommand));
        refused.Message.ShouldNotContain(nameof(HumanOnlyCommand));
    }

    [Fact]
    public async Task HumanOnlyMessageSentFromInsideAHandler_BelongsToTheAdmittedCall_AndIsNotGated()
    {
        CallAs(Caller.AiAgent);
        var outer = Context(new PlainCommand());
        var nested = Context(new HumanOnlyCommand());

        await _step.BeforeExecute(outer, CancellationToken.None);
        await _step.BeforeExecute(nested, CancellationToken.None);
        await _step.AfterExecute(nested, CancellationToken.None);
        await _step.AfterExecute(outer, CancellationToken.None);
    }

    [Fact]
    public async Task TheNextMessageAfterAnAdmittedOne_IsGatedAgain()
    {
        CallAs(Caller.AiAgent);
        var first = Context(new PlainCommand());

        await _step.BeforeExecute(first, CancellationToken.None);
        await _step.AfterExecute(first, CancellationToken.None);

        await Should.ThrowAsync<HumanOnlyOperationException>(() => _step.BeforeExecute(Context(new HumanOnlyCommand()), CancellationToken.None));
    }

    [Fact]
    public async Task ARefusedMessage_LeavesTheScope_SoTheNextOneIsGatedToo_AndTheRefusalReachesTheCaller()
    {
        CallAs(Caller.AiAgent);
        var refused = Context(new HumanOnlyCommand());

        var thrown = await Should.ThrowAsync<HumanOnlyOperationException>(() => _step.BeforeExecute(refused, CancellationToken.None));
        await Should.ThrowAsync<HumanOnlyOperationException>(() => _step.OnException(thrown, refused));

        await Should.ThrowAsync<HumanOnlyOperationException>(() => _step.BeforeExecute(Context(new HumanOnlyCommand()), CancellationToken.None));
    }

    [Fact]
    public async Task AdmittedMessage_StaysSubmitted_ForTheIdempotencyStepThatEntersItAgain()
    {
        CallAs(Caller.Person);
        var context = Context(new PlainCommand());

        await _step.BeforeExecute(context, CancellationToken.None);

        _callContext.Enter(context.Message).ShouldBeTrue("the idempotency step inside the gate must still see the message as the submitted one");
    }

    private void CallAs(Caller caller)
    {
        _caller.Setup(c => c.IsAiAgent).Returns(caller == Caller.AiAgent);
        _caller.Setup(c => c.IsInteractiveSession).Returns(caller == Caller.Person);
    }

    private static IReceiveContext<IMessage> Context(IMessage message) => new ReceiveContext<IMessage>(message);

    public sealed class PlainCommand : ICommand
    {
    }

    [HumanOnly]
    public sealed class HumanOnlyCommand : ICommand
    {
    }

    [InteractiveSessionOnly]
    public sealed class InteractiveOnlyCommand : ICommand
    {
    }

    [HumanOnly]
    [InteractiveSessionOnly]
    public sealed class HumanAndInteractiveOnlyCommand : ICommand
    {
    }
}
