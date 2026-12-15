using System.Linq;
using Squid.Core.Validators.Assistant;
using Squid.Message.Requests.Assistant;

namespace Squid.UnitTests.Validators;

public class ListAssistantConversationsRequestValidatorTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(42, true)]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(-3, false)]
    public void TheSpaceIsRequired_AndARealSpaceId(int? spaceId, bool expectedValid)
    {
        var result = new ListAssistantConversationsRequestValidator().Validate(new ListAssistantConversationsRequest { SpaceId = spaceId });

        result.IsValid.ShouldBe(expectedValid);
        if (!expectedValid) result.Errors.Select(e => e.PropertyName).ShouldContain(nameof(ListAssistantConversationsRequest.SpaceId));
    }
}
