using System.Text.Json;
using Squid.Core.Handlers.RequestHandlers.Deployments.Process;
using Squid.Core.Services.Deployments.Process;
using Squid.Message.Requests.Deployments.Process;

namespace Squid.UnitTests.Handlers.Deployments;

public class GetPackageReferencesRequestHandlerTests
{
    private readonly Mock<IDeploymentPackageReferenceService> _packageReferenceService = new();
    private readonly GetPackageReferencesRequestHandler _handler;

    public GetPackageReferencesRequestHandlerTests()
    {
        _handler = new GetPackageReferencesRequestHandler(_packageReferenceService.Object);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_ExposesDisabledStepFlag(bool stepIsDisabled)
    {
        _packageReferenceService
            .Setup(service => service.GetPackageReferencesAsync(17, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PackageReferenceDto>
            {
                new()
                {
                    ActionName = "Deploy API",
                    PackageReferenceName = "api",
                    PackageId = "api",
                    FeedId = 1,
                    FeedName = "Docker Hub",
                    LastReleaseVersion = "1.2.3",
                    StepIsDisabled = stepIsDisabled
                }
            });

        var response = await _handler.Handle(
            CreateContext(new GetPackageReferencesRequest { ProjectId = 17, ChannelId = 7 }).Object,
            CancellationToken.None);

        var item = response.Data.PackageReferences.ShouldHaveSingleItem();
        item.ActionName.ShouldBe("Deploy API");
        item.PackageReferenceName.ShouldBe("api");
        item.PackageId.ShouldBe("api");
        item.FeedId.ShouldBe(1);
        item.FeedName.ShouldBe("Docker Hub");
        item.LastReleaseVersion.ShouldBe("1.2.3");
        JsonSerializer.SerializeToElement(item, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetProperty("stepIsDisabled").GetBoolean().ShouldBe(stepIsDisabled);
    }

    private static Mock<IReceiveContext<GetPackageReferencesRequest>> CreateContext(GetPackageReferencesRequest request)
    {
        var context = new Mock<IReceiveContext<GetPackageReferencesRequest>>();
        context.Setup(value => value.Message).Returns(request);
        return context;
    }
}
