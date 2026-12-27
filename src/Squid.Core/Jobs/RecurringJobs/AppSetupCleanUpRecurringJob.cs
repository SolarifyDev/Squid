using Squid.Message.Commands.Apps;

namespace Squid.Core.Jobs.RecurringJobs;

public class AppSetupCleanUpRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "app-setup-clean-up";

    public string CronExpression => "30 4 * * *"; // daily at 4:30 AM

    public async Task Execute() => await mediator.SendAsync<DeleteFinishedAppSetupsCommand, DeleteFinishedAppSetupsResponse>(new DeleteFinishedAppSetupsCommand()).ConfigureAwait(false);
}
