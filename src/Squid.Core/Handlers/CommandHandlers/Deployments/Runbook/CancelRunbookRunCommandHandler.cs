using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Runbook;

public sealed class CancelRunbookRunCommandHandler(IRunbookTaskAccessGuard accessGuard, IServerTaskControlService control)
    : ICommandHandler<CancelRunbookRunCommand, CancelRunbookRunResponse>
{
    public async Task<CancelRunbookRunResponse> Handle(IReceiveContext<CancelRunbookRunCommand> context, CancellationToken cancellationToken)
    {
        var run = await accessGuard.GetCancellableRunAsync(context.Message.RunId, cancellationToken).ConfigureAwait(false);
        if (context.Message.SpaceId is int spaceId && spaceId != run.SpaceId)
            throw new RunbookEntityNotFoundException("Runbook Run", run.Id);
        await control.CancelRunbookTaskAsync(run.ServerTaskId, cancellationToken).ConfigureAwait(false);
        return new CancelRunbookRunResponse();
    }
}
