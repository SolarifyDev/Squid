using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Services.Deployments.Runbooks;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookInterruptedExecutionRecurringJobTests
{
    [Fact]
    public async Task Execute_OnlyRecoversUndispatchedPendingRunsPastFiveMinuteGracePeriod()
    {
        var runs = new Mock<IRunbookRunDataProvider>();
        DateTimeOffset capturedCutoff = default;
        runs.Setup(r => r.RecoverUndispatchedAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback<DateTimeOffset, CancellationToken>((cutoff, _) => capturedCutoff = cutoff)
            .Returns(Task.CompletedTask);

        var before = DateTimeOffset.UtcNow;
        var job = new RunbookInterruptedExecutionRecurringJob(runs.Object);
        await job.Execute();
        var after = DateTimeOffset.UtcNow;

        runs.Verify(r => r.RecoverUndispatchedAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        capturedCutoff.ShouldBeInRange(
            before - TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1),
            after - TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
    }
}
