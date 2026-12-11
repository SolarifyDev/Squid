using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.Secrets.Reveal;

namespace Squid.Core.Middlewares.PersonReveal;

/// <summary>
/// Around the handler, inside idempotency (whose record then holds the link, never the value): an AI agent's call that can make a value a person
/// must view once (<see cref="IPersonRevealService"/>) is refused before the handler when nobody could view it, and otherwise runs in one
/// transaction with the reveal slot that keeps the value, committed right after the handler answered and rolled back when anything fails. A
/// replayed answer never reaches here; it carries the link it was first answered with.
/// </summary>
public class PersonRevealSpecification<TContext>(IPersonRevealService reveal) : IPipeSpecification<TContext> where TContext : IContext<IMessage>
{
    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public Task BeforeExecute(TContext context, CancellationToken cancellationToken) => reveal.BeginAsync(context.Message, cancellationToken);

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken) => reveal.RevealToPersonAsync(context.Message, context.Result, cancellationToken);

    public async Task OnException(Exception ex, TContext context)
    {
        await reveal.AbandonAsync(context.Message).ConfigureAwait(false);

        ExceptionDispatchInfo.Capture(ex).Throw();
    }
}
