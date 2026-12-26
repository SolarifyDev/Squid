using System.Net;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Runbook;

public class RunRunbookCommandHandler(IRunbookService runbookService)
    : ICommandHandler<RunRunbookCommand, RunRunbookResponse>
{
    public async Task<RunRunbookResponse> Handle(
        IReceiveContext<RunRunbookCommand> context,
        CancellationToken cancellationToken)
    {
        var submission = await runbookService
            .SubmitRunAsync(context.Message, cancellationToken)
            .ConfigureAwait(false);

        if (submission.DispatchFailed)
        {
            return new RunRunbookResponse
            {
                Code = HttpStatusCode.ServiceUnavailable,
                Msg = "Runbook execution could not be dispatched to the background queue.",
                Data = submission.Run
            };
        }

        return new RunRunbookResponse
        {
            Code = HttpStatusCode.Accepted,
            Data = submission.Run
        };
    }
}
