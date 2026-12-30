using Squid.Message.Commands.Account;

namespace Squid.Core.Jobs.RecurringJobs;

public class MfaCleanupRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "mfa-record-cleanup";

    public string CronExpression => "*/15 * * * *";

    public async Task Execute() => await mediator.SendAsync<PurgeExpiredMfaRecordsCommand, PurgeExpiredMfaRecordsResponse>(new PurgeExpiredMfaRecordsCommand()).ConfigureAwait(false);
}
