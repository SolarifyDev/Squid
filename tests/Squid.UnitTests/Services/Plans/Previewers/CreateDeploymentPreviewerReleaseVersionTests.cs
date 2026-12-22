using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Deployments.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>A release that is not the version the caller named is one blocker under its own stable code, on the releaseId field, and nothing else is read.</summary>
public class CreateDeploymentPreviewerReleaseVersionTests
{
    [Fact]
    public async Task AReleaseOfAnotherVersion_IsABlocker_OnReleaseId_UnderAStableCode_AndReachesNothing()
    {
        var deployments = new Mock<IDeploymentService>();
        var reach = new Mock<IEnvironmentReach>();
        var preview = new PlanOperationPreviewDto();

        deployments.Setup(d => d.PreviewCreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReleaseVersionMismatchException(1, "1.1.0", "Release 1 of project \"Web Shop\" is version 1.0.0, not 1.1.0; version 1.1.0 is release 2."));

        var reached = await new CreateDeploymentPreviewer(deployments.Object, new Mock<ICallerOriginAccessor>().Object, reach.Object).PreviewAsync(new CreateDeploymentCommand { ReleaseId = 1, EnvironmentId = 1, ReleaseVersion = "1.1.0" }, preview, CancellationToken.None);

        var blocker = preview.Blockers.ShouldHaveSingleItem();
        (blocker.Code, blocker.Field, blocker.Message).ShouldBe((PlanIssueCodes.ReleaseVersionMismatch, "ReleaseId", "Release 1 of project \"Web Shop\" is version 1.0.0, not 1.1.0; version 1.1.0 is release 2."));
        reached.ShouldBeEmpty();
        preview.Details.ShouldBeEmpty();
        preview.Rich.ShouldBeNull();
        reach.VerifyNoOtherCalls();
    }

    [Fact]
    public void TheCode_IsPinned() => PlanIssueCodes.ReleaseVersionMismatch.ShouldBe("ReleaseVersionMismatch");
}
