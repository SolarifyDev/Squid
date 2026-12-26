using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Jobs.RecurringJobs;

public sealed class ProjectTriggerRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "project-triggers";

    public string CronExpression => "* * * * *";

    public async Task Execute() => await mediator.SendAsync<ProcessProjectTriggersCommand, ProcessProjectTriggersResponse>(new ProcessProjectTriggersCommand()).ConfigureAwait(false);
}
