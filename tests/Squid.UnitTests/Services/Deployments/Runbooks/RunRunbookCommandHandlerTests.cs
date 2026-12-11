using System.Net;
using Mediator.Net.Context;
using Squid.Core.Handlers.CommandHandlers.Deployments.Runbook;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunRunbookCommandHandlerTests
{
    [Fact]
    public async Task Handle_Returns503_WhenNoRunbookExecutorIsRegistered()
    {
        var service = new Mock<IRunbookService>();
        var command = new RunRunbookCommand { Id = 1, ProjectId = 2, SpaceId = 1, EnvironmentId = 3 };
        var context = new Mock<IReceiveContext<RunRunbookCommand>>();
        context.SetupGet(c => c.Message).Returns(command);

        var handler = new RunRunbookCommandHandler(service.Object, []);
        var response = await handler.Handle(context.Object, CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.ServiceUnavailable);
        service.Verify(s => s.RunAsync(It.IsAny<RunRunbookCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(TaskState.Pending, HttpStatusCode.Accepted)]
    [InlineData(TaskState.Executing, HttpStatusCode.Accepted)]
    [InlineData(TaskState.Failed, HttpStatusCode.ServiceUnavailable)]
    public async Task Handle_MapsRunStateToAdmissionStatus_WhenRunbookExecutorIsAvailable(string state, HttpStatusCode expectedCode)
    {
        var service = new Mock<IRunbookService>();
        var command = new RunRunbookCommand { Id = 1, ProjectId = 2, SpaceId = 1, EnvironmentId = 3 };
        var dto = new RunbookRunDto { Id = 10, RunbookId = 1, State = state };
        service.Setup(s => s.RunAsync(command, It.IsAny<CancellationToken>())).ReturnsAsync(dto);

        var context = new Mock<IReceiveContext<RunRunbookCommand>>();
        context.SetupGet(c => c.Message).Returns(command);

        var handler = new RunRunbookCommandHandler(service.Object, [Mock.Of<IRunbookTaskExecutor>()]);
        var response = await handler.Handle(context.Object, CancellationToken.None);

        response.Code.ShouldBe(expectedCode);
        response.Data.ShouldBeSameAs(dto);
    }
}
