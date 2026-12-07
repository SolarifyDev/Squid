using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Jobs.RecurringJobs;

public sealed class DeploymentTargetAvailabilityRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "deployment-target-availability";

    public string CronExpression => "* * * * *";

    public async Task Execute() => await mediator.SendAsync<ScanDeploymentTargetAvailabilityCommand, ScanDeploymentTargetAvailabilityResponse>(new ScanDeploymentTargetAvailabilityCommand()).ConfigureAwait(false);
}
