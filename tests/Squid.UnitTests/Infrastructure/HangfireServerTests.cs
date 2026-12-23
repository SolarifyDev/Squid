using Hangfire;
using Squid.Api.Extensions.Hangfire;
using Squid.Core.Services.Machines.Upgrade;

namespace Squid.UnitTests.Infrastructure;

public class HangfireServerTests
{
    // With Hangfire's own default a poll asked for in 3 seconds came up to 15 seconds late, so an upgrade was seen in steps of 15 seconds.
    [Fact]
    public void ScheduledJobs_AreLookedForMoreOftenThanAnUpgradeIsPolled()
    {
        var options = new BackgroundJobServerOptions();

        SquidHangfireRegistrar.ConfigureServer(options);

        options.SchedulePollingInterval.ShouldBeLessThan(UpgradeProgressPoller.Interval);
    }
}
