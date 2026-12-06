using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Machines.Enrollment;

namespace Squid.Core.Middlewares.TargetEnrollment;

/// <summary>
/// Holds a call that presents a target enrollment ticket to what the ticket authorizes (<see cref="ITargetEnrollmentGate"/>), after authorization,
/// space and validation have passed (the ticket's issuer must still be allowed the registration) and before the agent gate and idempotency. Only
/// the submitted message is held; a call without a ticket passes untouched. A first use that registers its target keeps the ticket taken; one
/// that fails gives it back.
/// </summary>
public class TargetEnrollmentSpecification<TContext>(IAgentCallContext callContext, ITargetEnrollmentGate gate) : IPipeSpecification<TContext> where TContext : IContext<IMessage>
{
    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public Task BeforeExecute(TContext context, CancellationToken cancellationToken) => callContext.IsSubmitted(context.Message) ? gate.BeginAsync(context.Message, cancellationToken) : Task.CompletedTask;

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken) => callContext.IsSubmitted(context.Message) ? gate.CompleteAsync(context.Result, cancellationToken) : Task.CompletedTask;

    // Only the submitted registration's failure gives its ticket back; a nested message failing inside it is its handler's to handle.
    public async Task OnException(Exception ex, TContext context)
    {
        if (callContext.IsSubmitted(context.Message)) await gate.AbandonAsync().ConfigureAwait(false);

        ExceptionDispatchInfo.Capture(ex).Throw();
    }
}
