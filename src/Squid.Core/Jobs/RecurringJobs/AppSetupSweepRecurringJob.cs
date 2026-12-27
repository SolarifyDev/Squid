using Squid.Message.Commands.Apps;

namespace Squid.Core.Jobs.RecurringJobs;

public class AppSetupSweepRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "app-setup-sweep";

    public string CronExpression => "* * * * *";

    public async Task Execute() => await mediator.SendAsync<SweepAppSetupsCommand, SweepAppSetupsResponse>(new SweepAppSetupsCommand()).ConfigureAwait(false);
}
