using Squid.Core.Handlers.RequestHandlers.Assistant;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Requests.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantAvailabilityServiceTests
{
    // Enabled needs a passing test to be saved at all, but the status is read as stored: both are required.
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task Available_OnlyWhenTheAssistantIsOn_AndItsConnectionWasTested(bool enabled, bool tested, bool expected)
    {
        var reader = new Mock<IAssistantModelStatusReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(enabled, AssistantModelOptionCatalog.Resolve(null), tested));

        var dto = await new AssistantAvailabilityService(reader.Object).GetAsync(CancellationToken.None);

        dto.Available.ShouldBe(expected);
    }

    [Fact]
    public async Task NothingSavedYet_IsNotAvailable()
    {
        var reader = new Mock<IAssistantModelStatusReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(AssistantModelStatus.Off);

        (await new AssistantAvailabilityService(reader.Object).GetAsync(CancellationToken.None)).Available.ShouldBeFalse();
    }

    [Fact]
    public async Task TheHandler_AnswersTheServicesAnswer_InTheResponseData()
    {
        var service = new Mock<IAssistantAvailabilityService>();
        service.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Squid.Message.Models.Assistant.AssistantAvailabilityDto { Available = true });
        var context = new Mock<Mediator.Net.Context.IReceiveContext<GetAssistantAvailabilityRequest>>();

        var response = await new GetAssistantAvailabilityRequestHandler(service.Object).Handle(context.Object, CancellationToken.None);

        response.Data.Available.ShouldBeTrue();
    }
}
