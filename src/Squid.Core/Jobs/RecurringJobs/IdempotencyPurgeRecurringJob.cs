using Squid.Message.Commands.Idempotency;

namespace Squid.Core.Jobs.RecurringJobs;

public class IdempotencyPurgeRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "idempotency-record-purge";

    public string CronExpression => "0 * * * *";

    public async Task Execute() => await mediator.SendAsync<PurgeIdempotencyRecordsCommand, PurgeIdempotencyRecordsResponse>(new PurgeIdempotencyRecordsCommand()).ConfigureAwait(false);
}
