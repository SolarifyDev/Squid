using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.Plans;

namespace Squid.Core.Middlewares.DryRun;

/// <summary>
/// The innermost step: a message marked in <see cref="IDryRunScope"/> stops here with <see cref="DryRunHaltException"/>, after space,
/// authorization, validation and idempotency have all passed and before its handler runs. Every other message passes untouched.
/// </summary>
public class DryRunSpecification<TContext>(IDryRunScope dryRun) : IPipeSpecification<TContext> where TContext : IContext<IMessage>
{
    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        if (dryRun.IsMarked(context.Message))
            throw new DryRunHaltException(context.Message.GetType());

        return Task.CompletedTask;
    }

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task OnException(Exception ex, TContext context)
    {
        ExceptionDispatchInfo.Capture(ex).Throw();

        return Task.CompletedTask;
    }
}
