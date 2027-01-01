using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Packages.Sources.BuiltIn;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>An app never runs its package's PreDeploy and PostDeploy scripts, and the publish that would first leave some out has to say so.</summary>
public partial class PublishServiceTests
{
    private readonly Mock<IChannelDataProvider> _channels = new();
    private readonly Mock<IStoredPackageScripts> _storedScripts = new();

    private static PackageFacts WithScripts(string scripts, PackageFacts facts = null)
    {
        facts ??= StaticOnly();

        if (scripts != null) facts.Values[PackageFactKeys.PackageScripts] = scripts;

        return facts;
    }

    private void GivenTheApp(params string[] packageStepValues)
    {
        _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, DeploymentProcessId = 77, VariableSetId = 71 });
        _data.Setup(d => d.OwnedActionPropertyValuesAsync(77, SpecialVariables.ActionTypes.TentaclePackage, SpecialVariables.Action.PackageRunScripts, It.IsAny<CancellationToken>())).ReturnsAsync([.. packageStepValues]);
        _channels.Setup(c => c.GetDefaultChannelByProjectIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new Channel { Id = 70 });
    }

    private void GivenStoredScripts(params string[] files) => _storedScripts.Setup(s => s.FindAsync(It.IsAny<BuiltInPackage>(), It.IsAny<CancellationToken>())).ReturnsAsync(files);

    private static Squid.Message.Commands.Publishing.PublishPackageCommand Without(string recipe = null)
    {
        var command = Command(recipe);
        command.WithoutPackageScripts = true;
        return command;
    }

    [Fact]
    public async Task ANewAppWithScripts_IsRefusedBeforeAnythingIsMade_AndNamesThem()
    {
        StoredPackage(WithScripts("PreDeploy.sh, postdeploy.ps1"));

        var refused = await Should.ThrowAsync<PackageScriptsNotRunException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        refused.Files.ShouldBe(["PreDeploy.sh", "postdeploy.ps1"]);
        _applications.ShouldBeEmpty();
        _releaseCommands.ShouldBeEmpty();
        _deploymentCommands.ShouldBeEmpty();
        (await Should.ThrowAsync<PackageScriptsNotRunException>(() => Service().PreviewAsync(Command(), CancellationToken.None))).Files.ShouldBe(refused.Files);
    }

    // An app from before has a package step that says nothing, and runs them; one that a person took the word out of, or set to True, is the same. Saying yes rebuilds the step, so it is true.
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(true, "True", true)]
    public async Task SayingWithoutThem_PublishesAndMakesTheStepsSaySo(bool published, string stepSays, bool ranBefore)
    {
        StoredPackage(WithScripts("PreDeploy.sh"));
        if (published) GivenTheApp([stepSays]);

        await Service().PublishAsync(Without(), CancellationToken.None);

        _applications.Single().RebuildSteps.ShouldBeTrue();
        _deploymentCommands.Count.ShouldBe(1);

        PreviewsAsANewProject();
        var preview = await Service().PreviewAsync(Without(), CancellationToken.None);

        preview.PackageScripts.Files.ShouldBe(["PreDeploy.sh"]);
        preview.PackageScripts.RanBefore.ShouldBe(ranBefore);
    }

    [Theory]
    [InlineData(false, "False")]
    [InlineData(false, "false")]
    [InlineData(true, "True")] // a person set it
    [InlineData(true, "#{RunThem}")]
    [InlineData(true, "")]
    [InlineData(true, "False", null)]
    [InlineData(true, "False", "True")]
    public async Task AnAppIsAsked_UntilEveryPackageStepSaysFalse(bool asked, params string[] stepValues)
    {
        StoredPackage(WithScripts("PreDeploy.sh"));
        GivenTheApp(stepValues);

        if (asked) await Should.ThrowAsync<PackageScriptsNotRunException>(() => Service().PublishAsync(Command(), CancellationToken.None));
        else await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Count.ShouldBe(asked ? 0 : 1);
        if (_applications.Count > 0) _applications[0].RebuildSteps.ShouldBeFalse();
    }

    [Fact]
    public async Task AVersionThatHasARelease_IsNotAskedAbout_BecauseItsReleaseDeploysAsItWas()
    {
        StoredPackage(WithScripts("PreDeploy.sh"));
        GivenTheApp([null]);
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555, Version = "1.2.3" });

        await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Single().RebuildSteps.ShouldBeFalse();
    }

    // Only a version stored before Squid noted them is read again.
    [Theory]
    [InlineData(null, new[] { "PostDeploy.sh" }, true, true)]
    [InlineData(null, new string[0], true, false)]
    [InlineData("none", new[] { "PostDeploy.sh" }, false, false)]
    [InlineData("PreDeploy.sh", new string[0], false, true)]
    public async Task TheStoredArchive_IsReadOnlyWhenTheFactsDoNotSay(string fact, string[] stored, bool read, bool refused)
    {
        StoredPackage(WithScripts(fact));
        GivenStoredScripts(stored);

        if (refused) await Should.ThrowAsync<PackageScriptsNotRunException>(() => Service().PublishAsync(Command(), CancellationToken.None));
        else await Service().PublishAsync(Command(), CancellationToken.None);

        _storedScripts.Verify(s => s.FindAsync(It.IsAny<BuiltInPackage>(), It.IsAny<CancellationToken>()), read ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task ARecipeThatDeploysNoPackageOnTheTarget_IsNotAsked()
    {
        StoredPackage(WithScripts("PreDeploy.sh", DockerfileOnly()));

        var command = Command("kubernetes-containers");
        command.Inputs = new() { ["image"] = "nginx:1" };

        await Service().PublishAsync(command, CancellationToken.None);

        _applications.Single().RebuildSteps.ShouldBeFalse();
    }
}
