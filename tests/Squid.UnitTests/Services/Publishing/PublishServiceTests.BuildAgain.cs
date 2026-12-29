using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.Recipes;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Building a version anew that was built before: what the script is told, for how long, and which apps cannot.</summary>
public partial class PublishServiceTests
{
    private static PublishPackageCommand Again(string dockerfile = null)
    {
        var command = WithDockerfile(dockerfile);
        command.BuildAgain = true;

        return command;
    }

    private void GivenABuiltApp(string stored = null)
    {
        GivenAnAppWithDockerfile("never", RecipeFacts.Node(site: false), "build");

        _data.Setup(d => d.FindEnvironmentVariableValueAsync(It.IsAny<int>(), "Squid.Publish.Input.buildAgain", 5, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
    }

    private void GivenAReleaseOfSteps(string script)
    {
        var action = new DeploymentActionSnapshotDataDto { Properties = { [SpecialVariables.Action.ScriptBody] = script } };

        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", Process = PublishProcessChange.Keep, Plan = new DeploymentPlan(), InputsChanged = true };
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555, Version = "1.2.3", ProjectDeploymentProcessSnapshotId = ProcessSnapshotId });
        _snapshots.Setup(s => s.LoadProcessSnapshotAsync(ProcessSnapshotId, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Data = new DeploymentProcessSnapshotDataDto { StepSnapshots = [new DeploymentStepSnapshotDataDto { ActionSnapshots = [action] }] } });
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Text)]
    public async Task BuildingAgain_GivesTheScriptAValueThatIsNewEachTime_AndNamesTheVersion(string dockerfile)
    {
        GivenABuiltApp();

        await Service().PublishAsync(Again(dockerfile), CancellationToken.None);
        await Service().PublishAsync(Again(dockerfile), CancellationToken.None);

        var values = _applications.Select(a => a.InputValues["buildAgain"]).ToList();

        values.ShouldAllBe(v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^1\.2\.3 [0-9a-f]{32}$"));
        values.Distinct().Count().ShouldBe(2);
        RecipeFacts.ScriptOf(_applications[0].Plan).ShouldContain("#{Squid.Publish.Input.buildAgain | ToBase64}");
    }

    // A run publishes more than once when it repairs something, and is one request.
    [Fact]
    public async Task PublishesOfOneRequest_GiveTheSameValue()
    {
        GivenABuiltApp();
        var placement = new PublishPlacement([1], BuildAgainRequest: Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));

        for (var i = 0; i < 2; i++) await Service().PublishAsync(Again(), placement, CancellationToken.None);

        _applications.Select(a => a.InputValues["buildAgain"]).ShouldBe(["1.2.3 00112233445566778899aabbccddeeff", "1.2.3 00112233445566778899aabbccddeeff"]);
    }

    // It counts for one publish. An app that never had it gets no empty variable.
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("1.2.2 0011223344556677", "")]
    public async Task ThePublishAfterIt_ClearsIt(string stored, string written)
    {
        GivenABuiltApp(stored);

        await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Single().InputValues.GetValueOrDefault("buildAgain").ShouldBe(written);
    }

    [Theory]
    [InlineData("static", null)]
    [InlineData("own dockerfile", null)]
    [InlineData("own dockerfile", Text)]
    public async Task AnAppSquidDoesNotBuild_IsRefused_InThePreviewToo(string project, string dockerfile)
    {
        GivenAnAppWithDockerfile(null, project == "static" ? StaticOnly() : DockerfileOnly());

        foreach (var send in new Func<Task>[] { () => Service().PublishAsync(Again(dockerfile), CancellationToken.None), () => Service().PreviewAsync(Again(dockerfile), CancellationToken.None) })
            (await Should.ThrowAsync<RecipeInputInvalidException>(send)).Input.ShouldBe("buildAgain");

        _applications.ShouldBeEmpty();
    }

    // Without it such a version would be deployed as it was, and nobody would be told.
    [Theory]
    [InlineData("docker build .", true)]
    [InlineData("'#{if Squid.Publish.Input.buildAgain}'", false)]
    public async Task AVersionWhoseStepsCannotDoIt_IsRefused(string script, bool refused)
    {
        GivenABuiltApp();
        GivenAReleaseOfSteps(script);

        var publish = () => Service().PublishAsync(Again(), CancellationToken.None);

        if (refused) (await Should.ThrowAsync<ReleaseWithoutSettingsException>(publish)).ShouldSatisfyAllConditions(e => e.Input.ShouldBe("buildAgain"), e => e.Missing.ShouldBe(ReleaseSettings.BuildAgain));
        else (await publish()).ReleaseId.ShouldBe(555);
    }

    // A plan is only carried out while its preview stays the same, so nothing that is new each time may be in it.
    [Fact]
    public async Task ThePreview_SaysSo_AndStaysTheSame()
    {
        GivenABuiltApp();

        var first = await Service().PreviewAsync(Again(), CancellationToken.None);
        var second = await Service().PreviewAsync(Again(), CancellationToken.None);
        var without = await Service().PreviewAsync(Command(), CancellationToken.None);

        (first.BuildsAgain, without.BuildsAgain).ShouldBe((true, false));
        first.Inputs.Keys.ShouldNotContain("buildAgain");
        second.StateStamp.ShouldBe(first.StateStamp);
        without.StateStamp.ShouldNotBe(first.StateStamp);
        Squid.Core.Services.Plans.Previewers.Publishing.PublishPackagePreviewer.DetailsOf(first).ShouldContain(l => l.StartsWith("Build the image anew"));
        Squid.Core.Services.Plans.Previewers.Publishing.PublishPackagePreviewer.DetailsOf(without).ShouldNotContain(l => l.StartsWith("Build the image anew"));
    }
}
