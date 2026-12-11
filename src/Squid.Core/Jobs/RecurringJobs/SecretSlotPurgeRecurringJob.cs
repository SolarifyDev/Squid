using Squid.Message.Commands.Secrets;

namespace Squid.Core.Jobs.RecurringJobs;

public class SecretSlotPurgeRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "secret-slot-purge";

    public string CronExpression => "*/15 * * * *";

    public async Task Execute() => await mediator.SendAsync<PurgeSecretSlotsCommand, PurgeSecretSlotsResponse>(new PurgeSecretSlotsCommand()).ConfigureAwait(false);
}
