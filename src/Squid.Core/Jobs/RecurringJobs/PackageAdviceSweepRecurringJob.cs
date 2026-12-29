using Squid.Message.Commands.Publishing;

namespace Squid.Core.Jobs.RecurringJobs;

public class PackageAdviceSweepRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "package-advice-sweep";

    public string CronExpression => "* * * * *";

    public async Task Execute() => await mediator.SendAsync<SweepPackageAdviceCommand, SweepPackageAdviceResponse>(new SweepPackageAdviceCommand()).ConfigureAwait(false);
}
