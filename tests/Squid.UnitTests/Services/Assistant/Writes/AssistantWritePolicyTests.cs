using Squid.Core.Services.Assistant.Writes;
using Squid.Core.Services.Assistant.Writes.Exceptions;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Assistant.Writes;

/// <summary>What the in-product assistant may apply: deploying an existing release, never in a protected environment.</summary>
public class AssistantWritePolicyTests
{
    private const string Deploy = "Deployment_CreateDeployment";

    private static readonly PlanRiskReasonDto Protected = new() { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 3, EnvironmentName = "Production" };

    [Fact]
    public void TheAllowedOperations_ArePinned_SoWideningThemIsADecisionAReviewerSees()
    {
        AssistantWritePolicy.AllowedOperationIds.ShouldBe([Deploy]);
    }

    [Fact]
    public void ADeployment_InAnUnprotectedEnvironment_IsAllowed()
    {
        Should.NotThrow(() => new AssistantWritePolicy().EnsureMayApply(Deploy, []));
    }

    [Theory]
    [InlineData("Project_CreateProject")]
    [InlineData("Release_CreateRelease")]
    [InlineData("Deployment_RollbackDeployment")]
    [InlineData("deployment_createdeployment")]
    [InlineData("")]
    [InlineData(null)]
    public void AnyOtherOperation_IsRefused(string operationId)
    {
        Should.Throw<AssistantOperationNotAllowedException>(() => new AssistantWritePolicy().EnsureMayApply(operationId, []));
    }

    [Fact]
    public void ADeployment_ToAProtectedEnvironment_IsRefused_AndNamesIt()
    {
        var refused = Should.Throw<AssistantProtectedEnvironmentException>(() => new AssistantWritePolicy().EnsureMayApply(Deploy, [Protected]));

        refused.EnvironmentName.ShouldBe("Production");
        refused.Message.ShouldContain("Production");
    }

    [Fact]
    public void AnOperationThatIsNotAllowed_IsRefusedAsThat_BeforeItsEnvironmentsAreLookedAt()
    {
        Should.Throw<AssistantOperationNotAllowedException>(() => new AssistantWritePolicy().EnsureMayApply("Project_CreateProject", [Protected]));
    }

    [Fact]
    public void TheErrorKinds_ArePinned()
    {
        AssistantOperationNotAllowedException.ErrorKind.ShouldBe("AssistantOperationNotAllowed");
        AssistantProtectedEnvironmentException.ErrorKind.ShouldBe("AssistantProtectedEnvironment");
    }
}
