using Mediator.Net;
using Mediator.Net.Context;
using Squid.Core.Handlers.CommandHandlers.ProjectTriggers;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers.Runtime;

public class ProjectTriggerRecurringJobTests
{
    [Fact]
    public async Task UnfinishedExternalScanDoesNotDelayAlreadyDueActionsAndDispatches()
    {
        var checking = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new Mock<IProjectTriggerDueScanner>();
        scanner.Setup(s => s.ScanDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(checking.Task);
        var worker = new Mock<IProjectTriggerWorker>();
        var handler = new ProcessProjectTriggersCommandHandler(scanner.Object, worker.Object);

        var running = handler.Handle(Context(new ProcessProjectTriggersCommand()), CancellationToken.None);
        worker.Verify(w => w.ExecutePendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        worker.Verify(w => w.DispatchPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        checking.SetResult(0);
        await running;
    }

    [Fact]
    public async Task FullBatchesAreDrainedBetweenMinuteScans()
    {
        var scanner = new Mock<IProjectTriggerDueScanner>();
        var worker = new Mock<IProjectTriggerWorker>();
        worker.SetupSequence(w => w.ExecutePendingAsync(32, default)).ReturnsAsync(32).ReturnsAsync(28);
        worker.SetupSequence(w => w.DispatchPendingAsync(32, default)).ReturnsAsync(32).ReturnsAsync(28);

        await new ProcessProjectTriggersCommandHandler(scanner.Object, worker.Object)
            .Handle(Context(new ProcessProjectTriggersCommand()), CancellationToken.None);

        worker.Verify(w => w.ExecutePendingAsync(32, default), Times.Exactly(2));
        worker.Verify(w => w.DispatchPendingAsync(32, default), Times.Exactly(2));
    }

    [Fact]
    public async Task EveryMinuteScansThenExecutesAndDispatchesOneSmallBatch()
    {
        var calls = new List<string>();
        var scanner = new Mock<IProjectTriggerDueScanner>();
        var worker = new Mock<IProjectTriggerWorker>();
        scanner.Setup(s => s.ScanDueAsync(It.IsInRange(1, 50, Moq.Range.Inclusive), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("scan")).ReturnsAsync(0);
        worker.Setup(w => w.ExecutePendingAsync(It.IsInRange(1, 50, Moq.Range.Inclusive), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("execute")).ReturnsAsync(0);
        worker.Setup(w => w.DispatchPendingAsync(It.IsInRange(1, 50, Moq.Range.Inclusive), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("dispatch")).ReturnsAsync(0);

        await new ProcessProjectTriggersCommandHandler(scanner.Object, worker.Object)
            .Handle(Context(new ProcessProjectTriggersCommand()), CancellationToken.None);

        calls.ShouldBe(new[] { "scan", "execute", "dispatch" });
    }

    [Fact]
    public async Task RecurringJobsDispatchThroughMediatorEveryMinute()
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.SendAsync<ProcessProjectTriggersCommand, ProcessProjectTriggersResponse>(
                It.IsAny<ProcessProjectTriggersCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessProjectTriggersResponse());
        mediator.Setup(m => m.SendAsync<ScanDeploymentTargetAvailabilityCommand, ScanDeploymentTargetAvailabilityResponse>(
                It.IsAny<ScanDeploymentTargetAvailabilityCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScanDeploymentTargetAvailabilityResponse());

        var triggerJob = new ProjectTriggerRecurringJob(mediator.Object);
        var targetJob = new DeploymentTargetAvailabilityRecurringJob(mediator.Object);

        await triggerJob.Execute();
        await targetJob.Execute();

        triggerJob.JobId.ShouldBe("project-triggers");
        triggerJob.CronExpression.ShouldBe("* * * * *");
        targetJob.JobId.ShouldBe("deployment-target-availability");
        targetJob.CronExpression.ShouldBe("* * * * *");
        mediator.Verify(m => m.SendAsync<ProcessProjectTriggersCommand, ProcessProjectTriggersResponse>(
            It.IsAny<ProcessProjectTriggersCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        mediator.Verify(m => m.SendAsync<ScanDeploymentTargetAvailabilityCommand, ScanDeploymentTargetAvailabilityResponse>(
            It.IsAny<ScanDeploymentTargetAvailabilityCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScanDeploymentTargetAvailabilityHandlerInvokesScannerWithBatchLimit()
    {
        var scanner = new Mock<IDeploymentTargetAvailabilityScanner>();
        var handler = new ScanDeploymentTargetAvailabilityCommandHandler(scanner.Object);

        await handler.Handle(Context(new ScanDeploymentTargetAvailabilityCommand()), CancellationToken.None);

        scanner.Verify(s => s.ScanAsync(ProjectTriggerRunPolicy.MaxBatchSize, CancellationToken.None), Times.Once);
    }

    private static IReceiveContext<T> Context<T>(T message) where T : Mediator.Net.Contracts.IMessage
    {
        var mock = new Mock<IReceiveContext<T>>();
        mock.SetupGet(c => c.Message).Returns(message);
        return mock.Object;
    }
}
