using Squid.Message.Commands.Machine;

namespace Squid.Core.Jobs.RecurringJobs;

public class AppAddressSweepRecurringJob(IMediator mediator) : IRecurringJob
{
    public string JobId => "app-address-sweep";

    public string CronExpression => "* * * * *";

    public async Task Execute() => await mediator.SendAsync<SweepAppAddressesCommand, SweepAppAddressesResponse>(new SweepAppAddressesCommand()).ConfigureAwait(false);
}
