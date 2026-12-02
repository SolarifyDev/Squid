using Squid.Core.Validators.Deployments;
using Squid.Message.Requests.Deployments.Interruption;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Requests.Events;

namespace Squid.UnitTests.Validators.Deployments;

public class DeliveryListSpaceValidatorsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public void CanonicalReleaseInterruptionAndEventLists_RequireASpace(int? spaceId, bool valid)
    {
        new ListReleasesRequestValidator().Validate(new ListReleasesRequest { SpaceId = spaceId, ProjectId = 3 }).IsValid.ShouldBe(valid);
        new ListTaskInterruptionsRequestValidator().Validate(new ListTaskInterruptionsRequest { SpaceId = spaceId, TaskId = 3 }).IsValid.ShouldBe(valid);
        new ListEventsRequestValidator().Validate(new ListEventsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
    }
}
