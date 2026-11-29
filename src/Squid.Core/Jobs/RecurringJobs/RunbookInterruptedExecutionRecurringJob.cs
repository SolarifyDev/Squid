using Squid.Core.Services.Deployments.Runbooks;

namespace Squid.Core.Jobs.RecurringJobs;

public sealed class RunbookInterruptedExecutionRecurringJob(IRunbookRunDataProvider runs) : IRecurringJob
{
    private static readonly TimeSpan DispatchGracePeriod = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WorkerGracePeriod = TimeSpan.FromMinutes(5);

    public string JobId => "runbook-interrupted-execution-recovery";

    public string CronExpression => "* * * * *";

    public Task Execute()
    {
        var now = DateTimeOffset.UtcNow;
        return runs.RecoverInterruptedAsync(now - DispatchGracePeriod, now - WorkerGracePeriod);
    }
}
