using Squid.Core.Handlers.CommandHandlers.Deployments.Release;
using Squid.Core.Services.Deployments.Release;
using Squid.Message.Commands.Deployments.Release;

namespace Squid.UnitTests.Handlers.Deployments;

public class DeleteReleaseCommandHandlerTests
{
    [Fact]
    public async Task Handle_DelegatesToTheReleaseServiceAndAnswersAResponse()
    {
        var releaseService = new Mock<IReleaseService>();
        var handler = new DeleteReleaseCommandHandler(releaseService.Object);

        var command = new DeleteReleaseCommand { ReleaseId = 42, SpaceId = 1 };
        var context = new Mock<IReceiveContext<DeleteReleaseCommand>>();
        context.Setup(c => c.Message).Returns(command);

        var result = await handler.Handle(context.Object, CancellationToken.None);

        result.ShouldNotBeNull();
        releaseService.Verify(s => s.DeleteReleaseAsync(command, It.IsAny<CancellationToken>()), Times.Once);
    }
}