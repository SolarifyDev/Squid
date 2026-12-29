using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;

namespace Squid.UnitTests.Services.Publishing;

public class LeaveOutOvertakenPublishPhaseTests
{
    private static readonly string AnApp = $$$"""{"{{{PublishedProjectMarker.JsonKey}}}":{"recipe":"static-site","packageId":"Acme.Web"}}""";

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, false)]
    public async Task OnlyAnAppThatHasNotBegun_IsLeftOut(bool isApp, bool isResume, bool hasNewer, bool isLeftOut)
    {
        var deployment = new Deployment { Id = 5 };
        var overtaken = new Mock<IOvertakenPublishes>();
        overtaken.Setup(o => o.FindNewerOnlineAsync(deployment, It.IsAny<CancellationToken>())).ReturnsAsync(hasNewer ? "1.0.1" : null);

        var ctx = new DeploymentTaskContext { Deployment = deployment, Project = new Project { Json = isApp ? AnApp : "{}" }, IsResume = isResume };
        var run = () => new LeaveOutOvertakenPublishPhase(overtaken.Object).ExecuteAsync(ctx, CancellationToken.None);

        if (isLeftOut) (await Should.ThrowAsync<PublishOvertakenException>(run)).Version.ShouldBe("1.0.1");
        else await run();
    }

    // The place in the environment is taken by the claim. Asked before it, a newer publish could still get online between the answer and the first step.
    [Fact]
    public void ItIsAsked_AfterTheClaim_AndBeforeAnythingIsPrepared()
    {
        var order = new LeaveOutOvertakenPublishPhase(null).Order;

        order.ShouldBeGreaterThan(new LoadDeploymentDataPhase(null, null, null, null, null, null).Order);
        order.ShouldBeGreaterThan(new LoadTaskPhase(null, null).Order);
        order.ShouldBeLessThan(new CheckRunningPartsPhase(null).Order);
    }

    [Theory]
    [InlineData("""{"SpecificMachineIds":[1]}""", """{"SpecificMachineIds":[1]}""", true)]
    [InlineData("""{"SpecificMachineIds":[1,2]}""", """{"SpecificMachineIds":[1]}""", true)]
    [InlineData("{}", """{"SpecificMachineIds":[1]}""", true)]
    [InlineData("{}", "{}", true)]
    [InlineData("""{"ExcludedMachineIds":[2]}""", """{"ExcludedMachineIds":[2,3]}""", true)]
    [InlineData("""{"SpecificMachineIds":[2]}""", """{"SpecificMachineIds":[1]}""", false)]
    [InlineData("""{"SpecificMachineIds":[1]}""", """{"SpecificMachineIds":[1,2]}""", false)]
    [InlineData("""{"SpecificMachineIds":[1]}""", "{}", false)]
    [InlineData("""{"ExcludedMachineIds":[2]}""", "{}", false)]
    [InlineData("""{"SkipActionIds":[9]}""", "{}", false)]
    public void ANewerOne_ReplacesOnlyWhatItDidItself(string newer, string older, bool replaces)
    {
        OvertakenPublishes.Replaces(new Deployment { Json = newer }, new Deployment { Json = older }).ShouldBe(replaces);
    }

    [Fact]
    public void ANewerOne_ForOneMachineOfItsOwn_DoesNotReplaceAnother() => OvertakenPublishes.Replaces(new Deployment { MachineId = 2, Json = "{}" }, new Deployment { MachineId = 1, Json = "{}" }).ShouldBeFalse();
}
