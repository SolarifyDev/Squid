using Squid.Core.Validators.Deployments;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.UnitTests.Validators;

public class CanonicalSpaceValidatorsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public void CanonicalProjectGroupAndEnvironmentReads_RequireASpace(int? spaceId, bool valid)
    {
        new ListProjectsRequestValidator().Validate(new ListProjectsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new ListProjectGroupsRequestValidator().Validate(new ListProjectGroupsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetProjectGroupRequestValidator().Validate(new GetProjectGroupRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new ListEnvironmentsRequestValidator().Validate(new ListEnvironmentsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetEnvironmentRequestValidator().Validate(new GetEnvironmentRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
    }
}
