using System.Net;
using Mediator.Net.Context;
using Squid.Core.Handlers.CommandHandlers.Deployments.Runbook;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunRunbookCommandHandlerTests
{
    [Theory]
    [InlineData(TaskState.Pending, false, HttpStatusCode.Accepted)]
    [InlineData(TaskState.Executing, false, HttpStatusCode.Accepted)]
    [InlineData(TaskState.Failed, false, HttpStatusCode.Accepted)]
    [InlineData(TaskState.Failed, true, HttpStatusCode.ServiceUnavailable)]
    public async Task Handle_MapsDispatchOutcomeToAdmissionStatus(
        string state, bool dispatchFailed, HttpStatusCode expectedCode)
    {
        var service = new Mock<IRunbookService>();
        var command = new RunRunbookCommand { Id = 1, ProjectId = 2, SpaceId = 1, EnvironmentId = 3 };
        var dto = new RunbookRunDto { Id = 10, RunbookId = 1, State = state };
        service.Setup(s => s.SubmitRunAsync(command, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookRunSubmission(dto, dispatchFailed));

        var context = new Mock<IReceiveContext<RunRunbookCommand>>();
        context.SetupGet(c => c.Message).Returns(command);

        var handler = new RunRunbookCommandHandler(service.Object);
        var response = await handler.Handle(context.Object, CancellationToken.None);

        response.Code.ShouldBe(expectedCode);
        response.Data.ShouldBeSameAs(dto);

        if (dispatchFailed)
        {
            response.Msg.ShouldNotBeNullOrWhiteSpace();
            response.Msg.ShouldNotBe("Success");
        }
        else
        {
            response.Msg.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Handle_Returns202Accepted_OnIdempotentReplayOfExecutionFailedRun()
    {
        var service = new Mock<IRunbookService>();
        var command = new RunRunbookCommand
        {
            Id = 1,
            ProjectId = 2,
            SpaceId = 1,
            EnvironmentId = 3,
            IdempotencyKey = Guid.NewGuid()
        };
        var dto = new RunbookRunDto { Id = 10, RunbookId = 1, State = TaskState.Failed };
        service.Setup(s => s.SubmitRunAsync(command, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookRunSubmission(dto, DispatchFailed: false));

        var context = new Mock<IReceiveContext<RunRunbookCommand>>();
        context.SetupGet(c => c.Message).Returns(command);

        var handler = new RunRunbookCommandHandler(service.Object);
        var response = await handler.Handle(context.Object, CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.Accepted);
        response.Data.ShouldBeSameAs(dto);
    }
}
