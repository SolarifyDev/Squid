using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.Core.Jobs.RecurringJobs;

public sealed class RunbookInterruptedExecutionRecurringJob(IMediator mediator) : IRecurringJob
{
    internal static readonly TimeSpan DispatchGracePeriod = TimeSpan.FromMinutes(5);

    public string JobId => "runbook-interrupted-execution-recovery";

    public string CronExpression => "* * * * *";

    public async Task Execute() =>
        await mediator.SendAsync<RecoverUndispatchedRunbooksCommand, RecoverUndispatchedRunbooksResponse>(
            new RecoverUndispatchedRunbooksCommand { DispatchGracePeriod = DispatchGracePeriod })
            .ConfigureAwait(false);
}
