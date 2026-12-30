using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

public partial class PublishServiceTests
{
    private const int ProcessSnapshotId = 44;

    private readonly Mock<IDeploymentSnapshotService> _snapshots = new();
    private AppVariablePlan _variables = new();
    private PublishTarget _variableTarget;

    private static AppVariablePlan OneSecret(AppVariableChange change = AppVariableChange.Set) => new() { Variables = [new PlannedAppVariable("DATABASE_URL", change, true, "postgres://hunter2")], HasAny = true, HasAnyInEnvironment = true, PrefixesInEnvironment = [AppVariableNames.Prefix] };

    private static PackageFacts DockerfileOnly() => Facts((PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"));

    private void GivenARelease(bool passesVariables)
    {
        var action = new DeploymentActionSnapshotDataDto();

        if (passesVariables) action.Properties[SpecialVariables.Action.ScriptVariablesFilePrefix] = AppVariableNames.Prefix;

        GivenTheApp();
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555, Version = "1.2.3", ProjectDeploymentProcessSnapshotId = ProcessSnapshotId });
        _snapshots.Setup(s => s.LoadProcessSnapshotAsync(ProcessSnapshotId, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Data = new DeploymentProcessSnapshotDataDto { StepSnapshots = [new DeploymentStepSnapshotDataDto { ActionSnapshots = [action] }] } });
    }

    private void SnapshotRefreshed(Times times) => _releases.Verify(r => r.UpdateReleaseVariableAsync(It.Is<UpdateReleaseVariableCommand>(c => c.ReleaseId == 555), It.IsAny<CancellationToken>()), times);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheProcess_PassesVariables_OnlyWhenTheAppHasSome(bool has)
    {
        StoredPackage(DockerfileOnly());
        if (has) _variables = OneSecret();

        await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Single().Plan.Steps.SelectMany(s => s.Actions).Any(a => a.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptVariablesFilePrefix) == AppVariableNames.Prefix).ShouldBe(has);
    }

    [Fact]
    public async Task TheVariables_AreStored_BeforeTheReleaseTakesItsSnapshot()
    {
        StoredPackage(DockerfileOnly());
        _variables = OneSecret();
        _applied.VariableSetId = 71;
        var order = new List<string>();
        _appVariables.Setup(v => v.ApplyAsync(71, 5, _variables, It.IsAny<CancellationToken>())).Callback(() => order.Add("stored")).ReturnsAsync(true);
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).Callback(() => order.Add("release")).ReturnsAsync((ReleaseEntity)null);

        await Service().PublishAsync(Command(), CancellationToken.None);

        order.ShouldBe(["stored", "release"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecipeThatCannotPassVariables_RefusesAnAppThatHasSome_BeforeAnythingIsWritten(bool preview)
    {
        StoredPackage(StaticOnly());
        PreviewsAsANewProject();
        _variables = OneSecret(AppVariableChange.Keep);

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => preview ? Service().PreviewAsync(Command(), CancellationToken.None) : Service().PublishAsync(Command(), CancellationToken.None));

        refused.Input.ShouldBe("variables");
        refused.Message.ShouldContain("static-site");
        _applications.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVersionMadeBeforeTheAppHadVariables_IsRefused_InsteadOfStartedWithoutThem(bool preview)
    {
        StoredPackage(DockerfileOnly());
        GivenExistingProcess(PublishProcessChange.Keep, false);
        GivenARelease(passesVariables: false);
        _variables = OneSecret(AppVariableChange.Keep);

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => preview ? Service().PreviewAsync(Command(), CancellationToken.None) : Service().PublishAsync(Command(), CancellationToken.None));

        refused.Message.ShouldContain("Upload the app again as a new version");
        _deploymentCommands.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(AppVariableChange.Set)]
    [InlineData(AppVariableChange.Keep)]    // corrected on the Variables page before this publish
    public async Task AVersionPublishedAgain_GetsTheValuesAsTheyAreNow(AppVariableChange change)
    {
        StoredPackage(DockerfileOnly());
        GivenExistingProcess(PublishProcessChange.Keep, false);
        GivenARelease(passesVariables: true);
        _variables = OneSecret(change);

        (await Service().PreviewAsync(Command(), CancellationToken.None)).Release.RefreshesVariables.ShouldBeTrue();
        await Service().PublishAsync(Command(), CancellationToken.None);

        SnapshotRefreshed(Times.Once());
    }

    [Fact]
    public async Task AVersionPublishedAgain_WithItsLastVariableRemoved_IsRefreshedToo()
    {
        StoredPackage(DockerfileOnly());
        GivenExistingProcess(PublishProcessChange.Keep, false);
        GivenARelease(passesVariables: true);
        _variables = new AppVariablePlan { Variables = [new PlannedAppVariable("OLD", AppVariableChange.Remove, true, null)] };
        _appVariables.Setup(v => v.ApplyAsync(It.IsAny<int>(), 5, _variables, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await Service().PreviewAsync(Command(), CancellationToken.None)).Release.RefreshesVariables.ShouldBeTrue();
        await Service().PublishAsync(Command(), CancellationToken.None);

        SnapshotRefreshed(Times.Once());
    }

    [Fact]
    public async Task ThePreview_NamesTheVariables_AndNeverTheirValues()
    {
        StoredPackage(DockerfileOnly());
        PreviewsAsANewProject();
        _variables = OneSecret();

        var preview = await Service().PreviewAsync(Command(), CancellationToken.None);

        var shown = preview.Variables.Single();

        (shown.Name, shown.Change, shown.IsSensitive).ShouldBe(("DATABASE_URL", AppVariableChange.Set, true));
        System.Text.Json.JsonSerializer.Serialize(preview).ShouldNotContain("hunter2");
        _appVariables.Verify(v => v.ApplyAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<AppVariablePlan>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
