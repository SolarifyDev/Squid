using Squid.Message.Commands.Apps;

namespace Squid.Core.Jobs.RecurringJobs;

public class AppDatabaseBackupRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "app-database-backup";

    // Which are due is known by the time of the last good one, so a missed night is made up for as soon as Squid runs again.
    public string CronExpression => "*/5 * * * *";

    public async Task Execute() => await mediator.SendAsync<StartDueAppDatabaseBackupsCommand, StartDueAppDatabaseBackupsResponse>(new StartDueAppDatabaseBackupsCommand()).ConfigureAwait(false);
}
