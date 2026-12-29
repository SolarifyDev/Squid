using Squid.Core.Services.Deployments.Release;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The preview of a publish: what it would create, described with the step types' display names, found by publishing's own checks, and nothing written.</summary>
public partial class PublishServiceTests
{
    private readonly Mock<IEnvironmentDataProvider> _environments = new();
    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly Mock<ILifecycleResolver> _lifecycles = new();
    private readonly Mock<ILifecycleProgressionEvaluator> _progression = new();
    private readonly Mock<IDeploymentActionDataProvider> _actions = new();
    private readonly Mock<IDeploymentActionPropertyDataProvider> _actionProperties = new();
    private List<DeploymentAction> _storedActions = [];
    private List<DeploymentActionProperty> _storedProperties = [];
    private List<int> _allowedEnvironments = [5];
    private List<Machine> _targets = [new Machine { Id = 2, Name = "web-02", SpaceId = SpaceId }, new Machine { Id = 1, Name = "web-01", SpaceId = SpaceId }, new Machine { Id = 3, Name = "elsewhere", SpaceId = SpaceId + 1 }];

    private PublishPreviewReaders Readers()
    {
        _environments.Setup(e => e.GetEnvironmentByIdInSpaceAsync(5, SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Id = 5, Name = "Production" });
        _machines.Setup(m => m.GetMachinesByFilterAsync(It.Is<HashSet<int>>(e => e.SetEquals(new[] { 5 })), It.IsAny<HashSet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _targets);

        _lifecycles.Setup(l => l.ResolveLifecycleAsync(7, 70, It.IsAny<CancellationToken>())).ReturnsAsync(new Lifecycle { Id = 33 });
        _progression.Setup(p => p.EvaluateProgressionForReleaseAsync(It.IsAny<int>(), 0, It.IsAny<CancellationToken>())).ReturnsAsync(() => new PhaseProgressionResult { AllowedEnvironmentIds = _allowedEnvironments });

        _actions.Setup(a => a.GetDeploymentActionsByStepIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _storedActions);
        _actionProperties.Setup(a => a.GetDeploymentActionPropertiesByActionIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _storedProperties);

        _runningParts.Setup(p => p.FindLeftAloneAsync(It.IsAny<Project>(), It.IsAny<DeploymentProcessSnapshotDataDto>(), It.IsAny<PartsDestination>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _partsLeftAloneOn);

        if (_volumes.Setups.Count == 0) _volumes.Setup(v => v.FindFilesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        return new PublishPreviewReaders(new ActionTypeDescriptorRegistry([new DeployPackageActionTypeDescriptor(), new RunScriptActionTypeDescriptor(), new SecretKeyDescriptor()]), _environments.Object, _machines.Object, _lifecycles.Object, _progression.Object, _actions.Object, _actionProperties.Object, _snapshots.Object, _channels.Object, _storedScripts.Object, _runningParts.Object, _volumes.Object);
    }

    private readonly Mock<IRunningParts> _runningParts = new();
    private List<string> _partsLeftAloneOn = [];

    private PlanApplicationPreview _previewed;

    private void PreviewsAsANewProject()
    {
        _applier.Setup(a => a.PreviewAsync(It.IsAny<PlanApplication>(), It.IsAny<CancellationToken>())).Callback<PlanApplication, CancellationToken>((a, _) => _applications.Add(a)).ReturnsAsync(() => _previewed ?? new PlanApplicationPreview { ProjectName = _applications.Last().ProjectName, ProjectCreated = true, LifecycleId = 22, Process = PublishProcessChange.Create, Plan = _applications.Last().Plan });
    }

    [Fact]
    public async Task Preview_DescribesTheProjectStepsReleaseAndDeployment_WithTheStepTypesDisplayNames()
    {
        StoredPackage(StaticOnly());
        PreviewsAsANewProject();

        var preview = await Service().PreviewAsync(Command(hostPort: 8088), CancellationToken.None);

        (preview.PackageId, preview.Version, preview.RecipeKind, preview.Process).ShouldBe(("Acme.Web", "1.2.3", StaticSiteRecipe.RecipeKind, PublishProcessChange.Create));
        (preview.Project.Id, preview.Project.Name, preview.Project.IsNew).ShouldBe((null, "Acme Web", true));
        preview.Steps.Select(s => (s.Name, s.Source, s.ActionType, s.ActionTypeName, s.PackageId)).ShouldBe([("Deploy package", PublishStepSource.Recipe, "Squid.TentaclePackage", "Deploy a Package", "Acme.Web"), ("Serve site", PublishStepSource.Recipe, "Squid.Script", "Run a Script", null)]);
        preview.Steps.ShouldAllBe(s => s.TargetRoles.SequenceEqual(new[] { "web" }));
        preview.Steps[1].Properties["Squid.Action.Script.ScriptBody"].ShouldMatch(@"^\(script, \d+ lines\)$", "a script is shown by its size, not its text");
        preview.Steps[1].Properties["Squid.Action.Script.Syntax"].ShouldBe("Bash");
        preview.Inputs.ShouldBe(new Dictionary<string, string> { ["hostPort"] = "8088", ["healthPath"] = "" });
        (preview.Release.Id, preview.Release.Version, preview.Release.IsNew).ShouldBe((null, "1.2.3", true));
        (preview.Deployment.EnvironmentId, preview.Deployment.EnvironmentName).ShouldBe((5, "Production"));
        preview.Deployment.TargetRoles.ShouldBe(["web"]);
        preview.Deployment.Targets.ShouldBe(["web-01", "web-02"], "the space's targets, by name");
        _progression.Verify(p => p.EvaluateProgressionForReleaseAsync(22, 0, It.IsAny<CancellationToken>()), Times.Once, "a new release follows the lifecycle the new project gets");
        NothingWasWritten();
    }

    [Fact]
    public async Task Preview_OfAVersionThatHasARelease_UsesIt_AndRunsTheDeploymentChecksOnIt()
    {
        StoredPackage(StaticOnly());
        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", Process = PublishProcessChange.Keep, Plan = new DeploymentPlan { Steps = [new PlanStep { Name = "Run", TargetRoles = ["web"], Actions = [new PlanAction { Name = "Run", ActionType = "Squid.Script" }] }] } };
        PreviewsAsANewProject();
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555 });
        _deployments.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = true, Steps = [new DeploymentPreviewStepResult { StepOrder = 2, StepName = "Notify", IsApplicable = false, Reason = "not in this environment" }, new DeploymentPreviewStepResult { StepOrder = 1, StepName = "Deploy package", IsApplicable = true }] });

        var preview = await Service().PreviewAsync(Command(), CancellationToken.None);

        (preview.Release.Id, preview.Release.IsNew, preview.Project.Id, preview.Project.IsNew).ShouldBe((555, false, 7, false));
        preview.Release.Steps.ShouldBe(["Deploy package", "Notify (skipped: not in this environment)"], "the release deploys the process it was saved with, as its deployment previews it");
        _deployments.Verify(d => d.PreviewDeploymentAsync(It.Is<DeploymentRequestPayload>(p => p.ReleaseId == 555 && p.EnvironmentId == 5), It.IsAny<CancellationToken>()), Times.Once);
        NothingWasWritten();
    }

    [Fact]
    public async Task Preview_OfANewVersionOfAnExistingProject_FollowsTheLifecycleOfItsChannel()
    {
        StoredPackage(StaticOnly());
        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", Process = PublishProcessChange.Rebuild, Plan = new DeploymentPlan { Steps = [new PlanStep { Name = "Run", TargetRoles = ["web"], Actions = [new PlanAction { Name = "Run", ActionType = "Squid.Script" }] }] } };
        PreviewsAsANewProject();

        var preview = await Service().PreviewAsync(Command(), CancellationToken.None);

        (preview.Release.IsNew, preview.Process).ShouldBe((true, PublishProcessChange.Rebuild));
        _progression.Verify(p => p.EvaluateProgressionForReleaseAsync(33, 0, It.IsAny<CancellationToken>()), Times.Once);
        _deployments.Verify(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>()), Times.Never, "there is no release to preview a deployment of yet");
    }

    // ── The process after publishing ────────────────────────────────────────

    [Fact]
    public async Task Preview_OfARebuild_PutsTheRecipesStepsInThePlaceOfTheOwnedOnes_AndKeepsAPersonsStepsWhereTheyAre()
    {
        StoredPackage(StaticOnly());
        GivenExistingProcess(PublishProcessChange.Rebuild);

        var preview = await Service().PreviewAsync(Command(), CancellationToken.None);

        preview.Steps.Select(s => (s.Name, s.Source)).ShouldBe([("Backup", PublishStepSource.Person), ("Deploy package", PublishStepSource.Recipe), ("Serve site", PublishStepSource.Recipe), ("Smoke test", PublishStepSource.Person)]);
        preview.Steps[0].Properties["Squid.Action.Script.ScriptBody"].ShouldBe("(script, 2 lines)");
        preview.Steps[0].Properties["Acme.Undeclared"].ShouldBe("(set)", "a key the spec does not declare is shown only as set");
    }

    [Fact]
    public async Task Preview_OfAKeptProcess_ListsEveryStepItHasNow_PublishingsAndAPersons()
    {
        StoredPackage(StaticOnly());
        GivenExistingProcess(PublishProcessChange.Keep);

        var preview = await Service().PreviewAsync(Command(), CancellationToken.None);

        preview.Steps.Select(s => (s.Name, s.Source)).ShouldBe([("Backup", PublishStepSource.Person), ("Old deploy", PublishStepSource.Publishing), ("Smoke test", PublishStepSource.Person)]);
        preview.Steps[1].PackageId.ShouldBe("Acme.Web");
        preview.Steps[1].Properties.Keys.ShouldNotContain("Squid.Action.Package.FeedId", "the step shows the package, not its reference keys");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Preview_OfAnExistingRelease_SaysWhenItsVariableSnapshotIsRefreshed(bool inputsChange, bool refreshes)
    {
        StoredPackage(StaticOnly());
        GivenExistingProcess(PublishProcessChange.Keep, inputsChange);
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555 });

        (await Service().PreviewAsync(Command(), CancellationToken.None)).Release.RefreshesVariables.ShouldBe(refreshes);
    }

    [Fact]
    public void ASecretKey_IsShownAsSecret_AnUndeclaredOneAsSet_AScriptByItsSize()
    {
        var spec = new SecretKeyDescriptor().Spec;

        PublishService.ShownValue(spec, "Acme.Password", "hunter2").ShouldBe("(secret)");
        PublishService.ShownValue(spec, "Acme.Other", "x").ShouldBe("(set)");
        PublishService.ShownValue(null, "Acme.Other", "x").ShouldBe("(set)");
        PublishService.ShownValue(RunScriptActionTypeDescriptor.Definition, "Squid.Action.Script.ScriptBody", "a\nb\n").ShouldBe("(script, 2 lines)");
        PublishService.ShownValue(RunScriptActionTypeDescriptor.Definition, "Squid.Action.Script.Syntax", "Bash").ShouldBe("Bash");
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("a\n", 1)]
    [InlineData("a\nb", 2)]
    [InlineData("a\r\nb\r\n", 2)]
    [InlineData("\n", 1)]
    public void LineCount_CountsLinesAsAnEditorDoes(string text, int lines) => PublishService.LineCount(text).ShouldBe(lines);

    // ── The stamp a plan is bound to ────────────────────────────────────────

    public enum StateChange { None, TargetAdded, ProjectChanged, ReleaseChanged }

    [Theory]
    [InlineData(StateChange.None, false)]
    [InlineData(StateChange.TargetAdded, true)]
    [InlineData(StateChange.ProjectChanged, true)]
    [InlineData(StateChange.ReleaseChanged, true)]
    public async Task TheStateStamp_ChangesWithTheTargetsTheProjectAndTheRelease(StateChange change, bool differs)
    {
        StoredPackage(StaticOnly());
        GivenExistingProcess(PublishProcessChange.Keep);
        var release = new ReleaseEntity { Id = 555, LastModifiedDate = DateTimeOffset.UnixEpoch };
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(release);
        var service = Service();

        var before = (await service.PreviewAsync(Command(), CancellationToken.None)).StateStamp;

        if (change == StateChange.TargetAdded) _targets = [.. _targets, new Machine { Id = 99, Name = "web-03", SpaceId = SpaceId }];
        if (change == StateChange.ProjectChanged) _previewed.ProjectLastModified = DateTimeOffset.UnixEpoch.AddSeconds(1);
        if (change == StateChange.ReleaseChanged) release.LastModifiedDate = DateTimeOffset.UnixEpoch.AddSeconds(1);

        var after = (await service.PreviewAsync(Command(), CancellationToken.None)).StateStamp;

        before.ShouldNotBeNullOrEmpty();
        (after != before).ShouldBe(differs);
    }

    private void GivenExistingProcess(PublishProcessChange process, bool inputsChange = false)
    {
        var plan = new DeploymentPlan { Steps = [new PlanStep { Name = "Deploy package", TargetRoles = ["web"], Actions = [new PlanAction { Name = "Deploy package", ActionType = "Squid.TentaclePackage", Package = new PlanPackageReference { PackageId = "Acme.Web" } }] }, new PlanStep { Name = "Serve site", TargetRoles = ["web"], Actions = [new PlanAction { Name = "Serve site", ActionType = "Squid.Script" }] }] };

        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", ProjectLastModified = DateTimeOffset.UnixEpoch, Process = process, Plan = plan, InputsChanged = inputsChange, ExistingSteps = [new ExistingProcessStep { Id = 1, Order = 1, TargetRoles = ["web"] }, new ExistingProcessStep { Id = 2, Order = 2, Owned = true, TargetRoles = ["web"] }, new ExistingProcessStep { Id = 3, Order = 3, TargetRoles = ["web"] }] };
        _storedActions = [new DeploymentAction { Id = 10, StepId = 1, Name = "Backup", ActionType = "Squid.Script" }, new DeploymentAction { Id = 20, StepId = 2, Name = "Old deploy", ActionType = "Squid.TentaclePackage" }, new DeploymentAction { Id = 30, StepId = 3, Name = "Smoke test", ActionType = "Squid.Script" }];
        _storedProperties = [new DeploymentActionProperty { ActionId = 10, PropertyName = "Squid.Action.Script.ScriptBody", PropertyValue = "tar czf backup.tgz .\necho done" }, new DeploymentActionProperty { ActionId = 10, PropertyName = "Acme.Undeclared", PropertyValue = "anything" }, new DeploymentActionProperty { ActionId = 20, PropertyName = "Squid.Action.Package.FeedId", PropertyValue = "9" }, new DeploymentActionProperty { ActionId = 20, PropertyName = "Squid.Action.Package.PackageId", PropertyValue = "Acme.Web" }];
        PreviewsAsANewProject();
    }

    // A spec with a secret key, as the IIS and Windows Service ones have.
    private sealed class SecretKeyDescriptor : IActionTypeDescriptor
    {
        public ActionTypeSpec Spec { get; } = new() { Type = "Acme.Secretive", DisplayName = "Secretive", Properties = [new PropertySpec { Key = "Acme.Password", Type = ActionPropertyType.String, Secret = true }], Status = ActionTypeStatus.Supported };
    }

    public enum PreviewRefusal { ReleaseNotDeployable, LifecycleRefusesANewRelease, NoTargetHasTheRole, EnvironmentMissing, BadInput, UnknownRecipe, PackageMissing }

    [Theory]
    [InlineData(PreviewRefusal.ReleaseNotDeployable, typeof(DeploymentValidationException))]
    [InlineData(PreviewRefusal.LifecycleRefusesANewRelease, typeof(PublishEnvironmentNotAllowedException))]
    [InlineData(PreviewRefusal.NoTargetHasTheRole, typeof(DeploymentValidationException))]
    [InlineData(PreviewRefusal.EnvironmentMissing, typeof(DeploymentEntityNotFoundException))]
    [InlineData(PreviewRefusal.BadInput, typeof(RecipeInputInvalidException))]
    [InlineData(PreviewRefusal.UnknownRecipe, typeof(PublishRecipeUnknownException))]
    [InlineData(PreviewRefusal.PackageMissing, typeof(Squid.Core.Services.Packages.BuiltIn.Exceptions.BuiltInPackageNotFoundException))]
    public async Task Preview_RefusesWhatPublishingWouldRefuse_AndWritesNothing(PreviewRefusal refusal, Type expected)
    {
        var command = Command();

        StoredPackage(StaticOnly());
        PreviewsAsANewProject();
        var service = Service();
        GivenPreviewRefusal(refusal, command);

        (await Should.ThrowAsync<Exception>(() => service.PreviewAsync(command, CancellationToken.None))).ShouldBeOfType(expected);
        NothingWasWritten();
    }

    private void GivenPreviewRefusal(PreviewRefusal refusal, Squid.Message.Commands.Publishing.PublishPackageCommand command)
    {
        switch (refusal)
        {
            case PreviewRefusal.ReleaseNotDeployable:
                _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, Process = PublishProcessChange.Keep, Plan = new DeploymentPlan { Steps = [new PlanStep { TargetRoles = ["web"] }] } };
                _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555 });
                _deployments.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = false, BlockingReasons = ["Environment 5 is not allowed by lifecycle 1 progression."] });
                break;
            case PreviewRefusal.LifecycleRefusesANewRelease: _allowedEnvironments = [4]; break;
            case PreviewRefusal.NoTargetHasTheRole: _targets = [new Machine { Name = "other-space", SpaceId = SpaceId + 1 }]; break;
            case PreviewRefusal.EnvironmentMissing: command.EnvironmentId = 6; break;
            case PreviewRefusal.BadInput: command.Inputs["hostPort"] = "70000"; break;
            case PreviewRefusal.UnknownRecipe: command.RecipeKind = "kubernetes"; break;
            case PreviewRefusal.PackageMissing: command.Version = "9.9.9"; break;
        }
    }

    private void NothingWasWritten()
    {
        _applier.Verify(a => a.ApplyAsync(It.IsAny<PlanApplication>(), It.IsAny<CancellationToken>()), Times.Never);
        _data.Verify(d => d.RunInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
        _data.Verify(d => d.LockPackageAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _releases.Verify(r => r.CreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        _releases.Verify(r => r.UpdateReleaseVariableAsync(It.IsAny<UpdateReleaseVariableCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        _deployments.Verify(d => d.CreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
