using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Messaging;

namespace Squid.Core.Middlewares.AgentGate;

/// <summary>
/// Decides who may send the submitted message, after authorization, space and validation have passed and before idempotency (a refused call
/// must not reserve its key) and the handler. Only the message the caller submitted is gated (<see cref="IAgentCallContext.Enter"/>); a message
/// its handler sends in turn belongs to the call already admitted. Refuses a <c>[HumanOnly]</c> command from an AI agent and an
/// <c>[InteractiveSessionOnly]</c> command from anyone but a person signed in interactively, then lets <see cref="IAgentRiskGate"/> decide an
/// AI agent's message by the space's agent policy and its risk. Nothing else changes for any other caller.
/// </summary>
public class AgentGateSpecification<TContext>(IAgentCallContext callContext, ICallerOriginAccessor callerOrigin, IAgentRiskGate riskGate) : IPipeSpecification<TContext> where TContext : IContext<IMessage>
{
    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public async Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        if (!callContext.Enter(context.Message)) return;

        var messageType = context.Message.GetType();

        EnsureNotHumanOnlyForAiAgent(messageType);
        EnsureInteractiveSessionWhenRequired(messageType);

        await riskGate.EnsureAllowedAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken)
    {
        callContext.Exit(context.Message);

        return Task.CompletedTask;
    }

    // A refused message must leave the scope too, or the next message the scope sends would pass as nested and skip the gate.
    public Task OnException(Exception ex, TContext context)
    {
        callContext.Exit(context.Message);

        ExceptionDispatchInfo.Capture(ex).Throw();

        return Task.CompletedTask;
    }

    private void EnsureNotHumanOnlyForAiAgent(Type messageType)
    {
        if (MessageMetadata.IsHumanOnly(messageType) && callerOrigin.IsAiAgent)
            throw new HumanOnlyOperationException(messageType.Name);
    }

    private void EnsureInteractiveSessionWhenRequired(Type messageType)
    {
        if (MessageMetadata.IsInteractiveSessionOnly(messageType) && !callerOrigin.IsInteractiveSession)
            throw new InteractiveSessionRequiredException(messageType.Name);
    }
}
