using Squid.Core.Validators.Deployments;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Requests.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Variable;

namespace Squid.UnitTests.Validators;

public class CanonicalProcessConfigurationValidatorsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public void CanonicalChannelLifecycleVariableSetAndProcessReads_RequireASpace(int? spaceId, bool valid)
    {
        new ListChannelsRequestValidator().Validate(new ListChannelsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetChannelRequestValidator().Validate(new GetChannelRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new ListLifecyclesRequestValidator().Validate(new ListLifecyclesRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetLifecycleDetailRequestValidator().Validate(new GetLifecycleDetailRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new ListVariableSetsRequestValidator().Validate(new ListVariableSetsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetVariableSetDetailRequestValidator().Validate(new GetVariableSetDetailRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new ListDeploymentProcessesRequestValidator().Validate(new ListDeploymentProcessesRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
    }
}
