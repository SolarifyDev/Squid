using Squid.Core.Handlers.RequestHandlers.Assistant;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Requests.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantAvailabilityServiceTests
{
    // The built-in assistant needs it to be on and its connection tested (enabling needs a passing test to be saved at all, but the status is read as stored: both are required); "My computer" needs only the administrator's
    // permission and no model connection at all. The assistant is available when either works, and the answer says which.
    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, true, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(true, false, true, false, true)]
    [InlineData(false, false, false, false, false)]
    public async Task Available_SaysTheBuiltInAssistantWorks_AndLocalEnginesSaysPeopleMayUseTheirOwnComputer(bool enabled, bool tested, bool allowLocal, bool expectedBuiltin, bool expectedLocal)
    {
        var reader = new Mock<IAssistantModelStatusReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(enabled, AssistantModelOptionCatalog.Resolve(null), tested, allowLocal));

        var dto = await new AssistantAvailabilityService(reader.Object).GetAsync(CancellationToken.None);

        dto.Builtin.ShouldBe(expectedBuiltin);
        dto.LocalEngines.ShouldBe(expectedLocal);
        dto.Available.ShouldBe(expectedBuiltin, "a client that does not know localEngines must not offer an assistant it cannot start");
    }

    // Nothing saved yet is the default: no built-in assistant, and "My computer" allowed (an unset option stands for yes), so a person can pair a computer without anyone configuring a model.
    [Fact]
    public async Task NothingSavedYet_OnlyMyComputerCanAnswer()
    {
        var reader = new Mock<IAssistantModelStatusReader>();
        reader.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(AssistantModelStatus.Off);

        var dto = await new AssistantAvailabilityService(reader.Object).GetAsync(CancellationToken.None);

        dto.Builtin.ShouldBeFalse();
        dto.LocalEngines.ShouldBeTrue();
        dto.Available.ShouldBeFalse();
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
