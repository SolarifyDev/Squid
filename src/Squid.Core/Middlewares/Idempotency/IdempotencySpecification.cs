using System.Net;
using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Message.Models.Idempotency;
using Squid.Message.Response;

namespace Squid.Core.Middlewares.Idempotency;

/// <summary>
/// Honours the <c>Idempotency-Key</c> of a submitted command, after authorization, space and validation have passed and right before the handler.
/// Every message is entered into <see cref="IAgentCallContext"/> so a message sent from inside a handler is known to be nested: only the
/// submitted command reserves the key. A replay stops the pipe before the handler with <see cref="IdempotentReplayException"/>, which this step
/// catches itself and turns into the stored response, so the steps around it complete normally and nothing reaches the exception filter.
/// A message marked for a dry run (<see cref="IDryRunScope"/>) never reserves its key: it stops before its handler, so nothing would complete it.
/// </summary>
public class IdempotencySpecification<TContext>(IAgentCallContext callContext, IIdempotencyService idempotency, IDryRunScope dryRun = null) : IPipeSpecification<TContext> where TContext : IContext<IMessage>
{
    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public async Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        if (!callContext.Enter(context.Message) || context.Message is not ICommand || dryRun?.IsMarked(context.Message) == true) return;

        var ticket = await idempotency.BeginAsync(context.Message, cancellationToken).ConfigureAwait(false);

        if (ticket != null) context.RegisterService(ticket);
    }

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task AfterExecute(TContext context, CancellationToken cancellationToken)
    {
        if (TicketOf(context) is { } ticket)
        {
            if (IsServerError(context.Result))
                await idempotency.AbandonAsync(ticket).ConfigureAwait(false);
            else
                await idempotency.CompleteAsync(ticket, context.Result, cancellationToken).ConfigureAwait(false);
        }

        callContext.Exit(context.Message);
    }

    // A handler that returns a 5xx envelope without throwing (e.g. 503 dispatch failure) must not poison the idempotency cache
    // or mark a plan operation completed; release the reservation so retries and plan resume can run it again.
    private static bool IsServerError(object result) =>
        result is SquidResponse { Code: >= HttpStatusCode.InternalServerError };

    // A replay answers with a task of the response itself: when the context holds no result, Mediator.Net answers with the result of the task
    // OnException returns, and Task.CompletedTask (like an async method's task) carries a VoidTaskResult the caller cannot cast.
    public Task OnException(Exception ex, TContext context)
    {
        callContext.Exit(context.Message);

        if (ex is IdempotentReplayException replay) return AnswerReplay(context, replay);

        return AbandonAndRethrowAsync(ex, context);
    }

    private static Task AnswerReplay(TContext context, IdempotentReplayException replay)
    {
        context.Result = replay.Response;

        return Task.FromResult(replay.Response);
    }

    private async Task AbandonAndRethrowAsync(Exception ex, TContext context)
    {
        if (TicketOf(context) is { } ticket) await idempotency.AbandonAsync(ticket).ConfigureAwait(false);

        ExceptionDispatchInfo.Capture(ex).Throw();
    }

    private static IdempotencyTicket TicketOf(TContext context) => context.TryGetService<IdempotencyTicket>(out var ticket) ? ticket : null;
}
