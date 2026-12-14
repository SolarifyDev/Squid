using Mediator.Net.Context;
using Squid.Core.Handlers.CommandHandlers.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookRetentionServiceTests
{
    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, null)]
    [InlineData(RunbookRunRetentionMode.Forever, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 1)]
    [InlineData(RunbookRunRetentionMode.Runs, 100)]
    [InlineData(RunbookRunRetentionMode.Days, 1)]
    [InlineData(RunbookRunRetentionMode.Days, 30)]
    public void EnsureValid_ValidPolicy_DoesNotThrow(RunbookRunRetentionMode mode, int? quantity)
    {
        var policy = new RunbookRunRetentionPolicy(mode, quantity);

        Should.NotThrow(() => RunbookRetentionService.EnsureValid(policy, "RunRetentionPolicy"));
    }

    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, 0)]
    [InlineData(RunbookRunRetentionMode.Default, 1)]
    [InlineData(RunbookRunRetentionMode.Forever, 0)]
    [InlineData(RunbookRunRetentionMode.Forever, 10)]
    [InlineData(RunbookRunRetentionMode.Runs, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 0)]
    [InlineData(RunbookRunRetentionMode.Runs, -1)]
    [InlineData(RunbookRunRetentionMode.Runs, int.MinValue)]
    [InlineData(RunbookRunRetentionMode.Days, null)]
    [InlineData(RunbookRunRetentionMode.Days, 0)]
    [InlineData(RunbookRunRetentionMode.Days, -7)]
    [InlineData(RunbookRunRetentionMode.Days, int.MinValue)]
    [InlineData((RunbookRunRetentionMode)999, null)]
    [InlineData((RunbookRunRetentionMode)999, 5)]
    [InlineData((RunbookRunRetentionMode)(-1), 5)]
    public void EnsureValid_InvalidPolicy_ThrowsRunbookValidationException(RunbookRunRetentionMode mode, int? quantity)
    {
        var policy = new RunbookRunRetentionPolicy(mode, quantity);

        var ex = Should.Throw<RunbookValidationException>(
            () => RunbookRetentionService.EnsureValid(policy, "RunRetentionPolicy"));

        ex.Code.ShouldBe("runbook.invalid_retention_policy");
        ex.Field.ShouldBe("RunRetentionPolicy");
    }

    [Fact]
    public async Task EnforceRetentionPolicyCommandHandler_DelegatesToProjectAndRunbookRetention()
    {
        var callOrder = new List<string>();
        var projectEnforcer = new Mock<IRetentionPolicyEnforcer>();
        var runbookRetention = new Mock<IRunbookRetentionService>();
        using var cts = new CancellationTokenSource();

        projectEnforcer
            .Setup(e => e.EnforceRetentionForAllProjectsAsync(cts.Token))
            .Callback(() => callOrder.Add("projects"))
            .ReturnsAsync(4);

        runbookRetention
            .Setup(r => r.EnforceAsync(cts.Token))
            .Callback(() => callOrder.Add("runbooks"))
            .Returns(Task.CompletedTask);

        var context = new Mock<IReceiveContext<EnforceRetentionPolicyCommand>>();
        context.SetupGet(c => c.Message).Returns(new EnforceRetentionPolicyCommand());

        var handler = new EnforceRetentionPolicyCommandHandler(projectEnforcer.Object, runbookRetention.Object);
        var response = await handler.Handle(context.Object, cts.Token);

        response.Data.ProjectCount.ShouldBe(4);
        callOrder.ShouldBe(["projects", "runbooks"]);
        projectEnforcer.Verify(e => e.EnforceRetentionForAllProjectsAsync(cts.Token), Times.Once);
        runbookRetention.Verify(r => r.EnforceAsync(cts.Token), Times.Once);
    }
}
