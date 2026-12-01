using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Runtime;

namespace Squid.Core.Jobs.RecurringJobs;

public sealed class DeploymentTargetAvailabilityRecurringJob(DeploymentTargetAvailabilityScanner scanner) : IRecurringJob
{
    public string JobId => "deployment-target-availability";
    public string CronExpression => "* * * * *";

    public Task Execute() => scanner.ScanAsync(ProjectTriggerRunPolicy.MaxBatchSize);
}
