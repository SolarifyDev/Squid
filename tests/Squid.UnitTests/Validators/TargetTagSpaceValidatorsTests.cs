using Squid.Core.Validators.TargetTags;
using Squid.Message.Commands.TargetTag;
using Squid.Message.Requests.TargetTag;

namespace Squid.UnitTests.Validators;

public class TargetTagSpaceValidatorsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public void CanonicalTargetTagMessages_RequireASpace(int? spaceId, bool valid)
    {
        new ListTargetTagsRequestValidator().Validate(new ListTargetTagsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new DeleteTargetTagCommandValidator().Validate(new DeleteTargetTagCommand { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
    }
}
