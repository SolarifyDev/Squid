using Squid.Message.Commands.BuiltInPackages;

namespace Squid.Core.Jobs.RecurringJobs;

public class BuiltInPackageRetentionRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "builtin-package-retention-enforcement";

    public string CronExpression => "0 4 * * *"; // daily at 4 AM

    public async Task Execute() => await mediator.SendAsync<EnforceBuiltInPackageRetentionCommand, EnforceBuiltInPackageRetentionResponse>(new EnforceBuiltInPackageRetentionCommand()).ConfigureAwait(false);
}
