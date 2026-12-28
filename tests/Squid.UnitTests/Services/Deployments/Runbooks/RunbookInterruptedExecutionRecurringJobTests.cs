using System.Linq;
using Mediator.Net;
using Mediator.Net.Context;
using Squid.Core.Handlers.CommandHandlers.Deployments.Runbook;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Message.Commands.Deployments.Runbook;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookInterruptedExecutionRecurringJobTests
{
    [Fact]
    public void Constructor_DependsOnlyOnIMediator_AvoidingCaptiveScopedDbContext()
    {
        var ctor = typeof(RunbookInterruptedExecutionRecurringJob).GetConstructors().Single();
        ctor.GetParameters().Select(p => p.ParameterType).ShouldBe([typeof(IMediator)]);
    }

    [Fact]
    public async Task Execute_DispatchesRecoverUndispatchedRunbooksCommandWithFiveMinuteGracePeriod()
    {
        var mediator = new Mock<IMediator>();
        RecoverUndispatchedRunbooksCommand captured = null;
        mediator.Setup(m => m.SendAsync<RecoverUndispatchedRunbooksCommand, RecoverUndispatchedRunbooksResponse>(
                It.IsAny<RecoverUndispatchedRunbooksCommand>(), It.IsAny<CancellationToken>()))
            .Callback<RecoverUndispatchedRunbooksCommand, CancellationToken>((cmd, _) => captured = cmd)
            .ReturnsAsync(new RecoverUndispatchedRunbooksResponse());

        var job = new RunbookInterruptedExecutionRecurringJob(mediator.Object);
        await job.Execute();

        captured.ShouldNotBeNull();
        captured.DispatchGracePeriod.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Handler_DelegatesGracePeriodToRunbookRunDataProviderUsingDatabaseClockOverload()
    {
        var runs = new Mock<IRunbookRunDataProvider>();
        var command = new RecoverUndispatchedRunbooksCommand { DispatchGracePeriod = TimeSpan.FromMinutes(7) };
        var context = new Mock<IReceiveContext<RecoverUndispatchedRunbooksCommand>>();
        context.SetupGet(c => c.Message).Returns(command);

        var handler = new RecoverUndispatchedRunbooksCommandHandler(runs.Object);
        var response = await handler.Handle(context.Object, CancellationToken.None);

        response.ShouldNotBeNull();
        runs.Verify(r => r.RecoverUndispatchedAsync(TimeSpan.FromMinutes(7), CancellationToken.None), Times.Once);
    }
}
