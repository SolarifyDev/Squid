using Squid.Core.Services.Deployments.Runbooks;
using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Runbook;

public sealed class RecoverUndispatchedRunbooksCommandHandler(IRunbookRunDataProvider runs)
    : ICommandHandler<RecoverUndispatchedRunbooksCommand, RecoverUndispatchedRunbooksResponse>
{
    public async Task<RecoverUndispatchedRunbooksResponse> Handle(
        IReceiveContext<RecoverUndispatchedRunbooksCommand> context,
        CancellationToken cancellationToken)
    {
        await runs.RecoverUndispatchedAsync(context.Message.DispatchGracePeriod, cancellationToken).ConfigureAwait(false);
        return new RecoverUndispatchedRunbooksResponse();
    }
}
