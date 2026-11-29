using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Packages.Cleanup;

namespace Squid.UnitTests.Services.Deployments.Execution.Packages.Cleanup;

public class AcquiredPackageCleanupHandlerTests
{
    public static TheoryData<string, bool> Events => new()
    {
        { nameof(DeploymentSucceededEvent), true },
        { nameof(DeploymentFailedEvent), true },
        { nameof(DeploymentCancelledEvent), true },
        { nameof(DeploymentPausedEvent), false },
        { nameof(DeploymentTimedOutEvent), false },
        { nameof(DeploymentStartingEvent), false }
    };

    private static DeploymentLifecycleEvent Build(string name)
    {
        var context = new DeploymentEventContext();

        return name switch
        {
            nameof(DeploymentSucceededEvent) => new DeploymentSucceededEvent(context),
            nameof(DeploymentFailedEvent) => new DeploymentFailedEvent(context),
            nameof(DeploymentCancelledEvent) => new DeploymentCancelledEvent(context),
            nameof(DeploymentPausedEvent) => new DeploymentPausedEvent(context),
            nameof(DeploymentTimedOutEvent) => new DeploymentTimedOutEvent(context),
            _ => new DeploymentStartingEvent(context)
        };
    }

    [Theory]
    [MemberData(nameof(Events))]
    public async Task OnlyAnEndedDeployment_HasItsCopiesRemovedAndTheSweepRun(string eventName, bool cleaned)
    {
        var cleaner = new Mock<IAcquiredPackageCleaner>();
        var acquired = new PackageAcquisitionResult("/tmp/squid-packages/5/abc/Acme.Web.1.0.0.zip", "Acme.Web", "1.0.0", 5, "abc");
        var handler = new AcquiredPackageCleanupHandler(cleaner.Object);

        handler.Initialize(new DeploymentTaskContext { Deployment = new Deployment { Id = 5 }, AcquiredPackages = new Dictionary<string, PackageAcquisitionResult> { ["Acme.Web"] = acquired } });

        await handler.HandleAsync(Build(eventName), CancellationToken.None);

        cleaner.Verify(c => c.RemoveCopies(5, It.Is<IEnumerable<PackageAcquisitionResult>>(a => a.Single() == acquired)), cleaned ? Times.Once() : Times.Never());
        cleaner.Verify(c => c.SweepEndedAsync(It.IsAny<CancellationToken>()), cleaned ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task DeploymentThatNeverLoaded_StillRunsTheSweep()
    {
        var cleaner = new Mock<IAcquiredPackageCleaner>();
        var handler = new AcquiredPackageCleanupHandler(cleaner.Object);

        handler.Initialize(new DeploymentTaskContext());

        await handler.HandleAsync(new DeploymentFailedEvent(new DeploymentEventContext()), CancellationToken.None);

        cleaner.Verify(c => c.RemoveCopies(It.IsAny<int>(), It.IsAny<IEnumerable<PackageAcquisitionResult>>()), Times.Never());
        cleaner.Verify(c => c.SweepEndedAsync(It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public void RunsAfterTheActivityLoggerAndTheAuditHandler()
    {
        new AcquiredPackageCleanupHandler(Mock.Of<IAcquiredPackageCleaner>()).Order.ShouldBeGreaterThan(1000);
    }
}
