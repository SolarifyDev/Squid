using System.Linq;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>
/// The environments a deployment reaches: those of every target it would really run on (the matched targets of its applicable steps, after the machines
/// chosen or left out), asked of the same reach the protected-environment check uses for a machine. A deployment that runs on the server reaches none.
/// </summary>
public class CreateDeploymentPreviewerReachTests
{
    private readonly Mock<IEnvironmentReach> _reach = new();

    private async Task<IReadOnlyCollection<int>> PreviewAsync(DeploymentPreviewResult result)
    {
        var deployments = new Mock<IDeploymentService>();
        deployments.Setup(d => d.PreviewCreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);

        return await new CreateDeploymentPreviewer(deployments.Object, new Mock<ICallerOriginAccessor>().Object, _reach.Object).PreviewAsync(new CreateDeploymentCommand { ReleaseId = 2, EnvironmentId = 1 }, new PlanOperationPreviewDto(), CancellationToken.None);
    }

    private static DeploymentPreviewStepResult Step(bool applicable, params int[] machines) => new() { StepName = "s", IsApplicable = applicable, MatchedTargets = machines.Select(id => new DeploymentPreviewTargetResult { MachineId = id, MachineName = $"m{id}" }).ToList() };

    [Fact]
    public async Task TheEnvironmentsOfEveryMatchedTarget_OfAnApplicableStep_AreReported_OncePerMachine()
    {
        IEnumerable<(ResourceKind Kind, int Id)> asked = null;
        _reach.Setup(r => r.EnvironmentIdsAsync(It.IsAny<IEnumerable<(ResourceKind Kind, int Id)>>(), It.IsAny<CancellationToken>())).Callback((IEnumerable<(ResourceKind Kind, int Id)> resources, CancellationToken _) => asked = resources.ToList()).ReturnsAsync([1, 9]);

        var reached = await PreviewAsync(new DeploymentPreviewResult { ReleaseVersion = "1", EnvironmentName = "Dev", Steps = [Step(true, 11, 12), Step(true, 12, 13), Step(false, 99)] });

        reached.ShouldBe([1, 9]);
        asked.ShouldBe([(ResourceKind.Machine, 11), (ResourceKind.Machine, 12), (ResourceKind.Machine, 13)], "the machines the deployment runs on, and none that only a skipped step matched");
    }

    [Fact]
    public async Task ADeploymentThatRunsOnTheServer_ReachesNothingMore()
    {
        var reached = await PreviewAsync(new DeploymentPreviewResult { ReleaseVersion = "1", EnvironmentName = "Dev", Steps = [new() { StepName = "s", IsApplicable = true, IsRunOnServer = true }, new() { StepName = "t", IsApplicable = true, IsStepLevelOnly = true }] });

        reached.ShouldBeEmpty();
        _reach.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ABlockedPreview_ReachesNothing_AndAsksNothing()
    {
        (await PreviewAsync(new DeploymentPreviewResult { BlockingReasons = ["Release 2 was not found."] })).ShouldBeEmpty();
        _reach.VerifyNoOtherCalls();
    }
}
