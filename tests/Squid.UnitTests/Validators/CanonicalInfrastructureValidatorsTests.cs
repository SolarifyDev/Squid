using Squid.Core.Validators.Deployments;
using Squid.Core.Validators.Machines;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Requests.Deployments.Account;
using Squid.Message.Requests.Deployments.Certificate;
using Squid.Message.Requests.Machines;

namespace Squid.UnitTests.Validators;

public class CanonicalInfrastructureValidatorsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public void CanonicalSpaceReads_RequireASpace(int? spaceId, bool valid)
    {
        new ListMachinesRequestValidator().Validate(new ListMachinesRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetMachineRequestValidator().Validate(new GetMachineRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new ListDeploymentAccountsRequestValidator().Validate(new ListDeploymentAccountsRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetDeploymentAccountRequestValidator().Validate(new GetDeploymentAccountRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new ListCertificatesRequestValidator().Validate(new ListCertificatesRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetCertificateRequestValidator().Validate(new GetCertificateRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void CanonicalMachinePolicyWrites_RequireThePolicy(bool withPolicy, bool valid)
    {
        var policy = withPolicy ? new MachinePolicyDto { Name = "p", SpaceId = 1 } : null;

        new CreateMachinePolicyCommandValidator().Validate(new CreateMachinePolicyCommand { MachinePolicy = policy }).IsValid.ShouldBe(valid);
        new UpdateMachinePolicyCommandValidator().Validate(new UpdateMachinePolicyCommand { Id = 2, MachinePolicy = policy }).IsValid.ShouldBe(valid);
    }
}
