using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.UnitTests.Services.Publishing.PublicValueChecks;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Publishing;
using Squid.Message.Events.Deployments.Deployment;
using Squid.Message.Events.Deployments.Release;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing.OwnSteps;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using Squid.UnitTests.Services.Publishing.Recipes;

namespace Squid.UnitTests.Services.Publishing;

public partial class PublishServiceTests
{
    private const int SpaceId = 3;
    private const int FeedId = 9;

    private readonly Mock<IBuiltInFeedLocator> _feeds = new();
    private readonly Mock<IBuiltInPackageDataProvider> _packages = new();
    private readonly Mock<IDeploymentPlanApplier> _applier = new();
    private readonly Mock<IReleaseDataProvider> _releaseData = new();
    private readonly Mock<IReleaseService> _releases = new();
    private readonly Mock<IDeploymentService> _deployments = new();
    private readonly Mock<IPublishedProjectDataProvider> _data = new();
    private readonly Mock<IPublisherOwnership> _ownership = new();
    private readonly Mock<IAppVariableService> _appVariables = new();
    private readonly PublicValueTestSupport _publicValues = new();
    private readonly Mock<IPersonBehindCall> _person = new();
    private readonly List<PlanApplication> _applications = new();
    private readonly List<CreateReleaseCommand> _releaseCommands = new();
    private readonly List<ReleaseDraftOptions> _releaseOptions = new();
    private readonly List<CreateDeploymentCommand> _deploymentCommands = new();
    private AppliedPlan _applied = new() { ProjectId = 7, ChannelId = 70, ProjectCreated = true, PackageActionNames = ["Deploy package"] };

    public PublishServiceTests()
    {
        _feeds.Setup(f => f.GetAsync(SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalFeed { Id = FeedId });
        GivenStoredScripts();
        _snapshots.Setup(s => s.CaptureProjectProcessAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDataDto());
        _data.Setup(d => d.OwnedActionPropertyValuesAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _applier.Setup(a => a.ApplyAsync(It.IsAny<PlanApplication>(), It.IsAny<CancellationToken>())).Callback<PlanApplication, CancellationToken>((a, _) => _applications.Add(a)).ReturnsAsync(() => _applied);
        _releases.Setup(r => r.CreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>())).Callback<CreateReleaseCommand, ReleaseDraftOptions, CancellationToken>((c, o, _) => { _releaseCommands.Add(c); _releaseOptions.Add(o); }).ReturnsAsync(new ReleaseCreatedEvent { Release = new ReleaseDto { Id = 700 } });
        _appVariables.Setup(v => v.PlanAsync(It.IsAny<Project>(), It.IsAny<int>(), It.IsAny<PublishTarget>(), It.IsAny<IReadOnlyList<AppVariableModel>>(), It.IsAny<CancellationToken>())).Callback<Project, int, PublishTarget, IReadOnlyList<AppVariableModel>, CancellationToken>((_, _, target, _, _) => _variableTarget = target).ReturnsAsync(() => _variables);
        _data.Setup(d => d.RunInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>())).Returns((Func<CancellationToken, Task> work, CancellationToken token) => work(token));
        _deployments.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = true });
        _deployments.Setup(d => d.CreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>())).Callback<CreateDeploymentCommand, CancellationToken>((c, _) => _deploymentCommands.Add(c)).ReturnsAsync(new DeploymentCreatedEvent { TaskId = 9000, Deployment = new DeploymentDto { Id = 800 } });
    }

    private PublishService Service()
    {
        var registry = new DeployRecipeRegistry([new StaticSiteRecipe(), new DockerfileRecipe(), new Squid.Core.Services.Publishing.Recipes.Kubernetes.KubernetesContainersRecipe(), new BuildRecipe([new NodeBuild(), new PythonBuild(), new DotNetBuild()]), .. _moreRecipes]);

        return new PublishService(_feeds.Object, _packages.Object, Mock.Of<IBuiltInPackageVersionLock>(), registry, _applier.Object, _releaseData.Object, _releases.Object, _deployments.Object, _data.Object, _ownership.Object, _appVariables.Object, _publicValues.Guard, new OwnStepsGuard(_snapshots.Object, _releaseData.Object, _person.Object), Readers());
    }

    private void StoredPackage(PackageFacts facts, string packageId = "Acme.Web", string version = "1.2.3")
    {
        var package = new BuiltInPackage { SpaceId = SpaceId, FeedId = FeedId, PackageId = packageId, Version = version, Sha256 = "ab12", Facts = facts == null ? null : PackageFactsJson.Serialize(facts), PublicValues = _publicValues.Package(packageId).PublicValues };

        _packages.Setup(p => p.GetAsync(FeedId, packageId, version, It.IsAny<CancellationToken>())).ReturnsAsync(package);
    }

    private static PackageFacts Facts(params (string, string)[] values)
    {
        var facts = new PackageFacts();

        foreach (var (key, value) in values) facts.Values[key] = value;

        return facts;
    }

    private static PackageFacts StaticOnly() => Facts((PackageFactKeys.MarkerIndexHtml, "true"), (PackageFactKeys.MarkerIndexHtmlDir, "."));

    private static PackageFacts StaticAndDockerfile() => Facts((PackageFactKeys.MarkerIndexHtml, "true"), (PackageFactKeys.MarkerIndexHtmlDir, "."), (PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"));

    private static PublishPackageCommand Command(string recipe = null, int hostPort = 8080) => new() { SpaceId = SpaceId, PackageId = "Acme.Web", Version = "1.2.3", RecipeKind = recipe, EnvironmentId = 5, TargetRoles = ["web"], Inputs = new() { ["hostPort"] = hostPort.ToString() }, ProjectName = "Acme Web" };

    [Fact]
    public async Task Publish_StaticSite_AppliesTheRenderedPlan_CreatesTheReleaseAndDeploys()
    {
        StoredPackage(StaticOnly());

        var result = await Service().PublishAsync(Command(), CancellationToken.None);

        var application = _applications.Single();

        application.ShouldSatisfyAllConditions(a => a.SpaceId.ShouldBe(SpaceId), a => a.FeedId.ShouldBe(FeedId), a => a.PackageId.ShouldBe("Acme.Web"), a => a.RecipeKind.ShouldBe("static-site"), a => a.ProjectName.ShouldBe("Acme Web"));
        application.Plan.Steps.Count.ShouldBe(2);

        var release = _releaseCommands.Single();

        release.ShouldSatisfyAllConditions(r => r.ProjectId.ShouldBe(7), r => r.ChannelId.ShouldBe(70), r => r.Version.ShouldBe("1.2.3"), r => r.SpaceId.ShouldBe(SpaceId));
        release.SelectedPackages.Single().ShouldSatisfyAllConditions(p => p.ActionName.ShouldBe("Deploy package"), p => p.PackageReferenceName.ShouldBe("Acme.Web"), p => p.Version.ShouldBe("1.2.3"), p => p.FeedId.ShouldBe(FeedId));
        _releaseOptions.Single().OnlyActions.ShouldBe(["Deploy package"], "publishing works out only the steps it owns; a person's steps keep today's behaviour");

        _deploymentCommands.Single().ShouldSatisfyAllConditions(d => d.ReleaseId.ShouldBe(700), d => d.EnvironmentId.ShouldBe(5), d => d.SpaceId.ShouldBe(SpaceId));
        result.ShouldSatisfyAllConditions(r => r.ProjectId.ShouldBe(7), r => r.ReleaseId.ShouldBe(700), r => r.DeploymentId.ShouldBe(800), r => r.TaskId.ShouldBe(9000), r => r.RecipeKind.ShouldBe("static-site"), r => r.ProjectCreated.ShouldBeTrue());
    }

    [Fact]
    public async Task Publish_TakesTheLockOnPackageAndSpace_AndKeepsTheInputsForTheEnvironment()
    {
        StoredPackage(StaticOnly());

        await Service().PublishAsync(Command(hostPort: 8081), CancellationToken.None);

        _data.Verify(d => d.LockPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>()), Times.Once);
        _applications.Single().InputValues.ShouldBe(new Dictionary<string, string> { ["hostPort"] = "8081", ["healthPath"] = "" });
        _applications.Single().EnvironmentId.ShouldBe(5);
    }

    // Only a new app gets an owner with its publish, and only one published from Apps: nobody else is let past the right to change variables.
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    public async Task WhoWillOwnTheApp_IsSaidToWhoeverJudgesItsVariables(bool placed, bool isNew, bool willOwn, bool said)
    {
        StoredPackage(StaticOnly());
        if (!isNew) _data.Setup(p => p.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, ProjectGroupId = 8, VariableSetId = 71 });
        _ownership.Setup(o => o.WillOwnAsync(SpaceId, It.IsAny<int?>(), 5, It.IsAny<CancellationToken>())).ReturnsAsync(willOwn);

        var command = Command();
        command.Variables = [new AppVariableModel { Name = "A", Value = "1" }];
        await Service().PublishAsync(command, placed ? new PublishPlacement([41]) : null, CancellationToken.None);

        _appVariables.Verify(v => v.PlanAsync(It.IsAny<Project>(), SpaceId, It.Is<PublishTarget>(t => t.CallerWillOwnIt == said), command.Variables, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task OnlyANewAppPublishedFromApps_BelongsToItsPublisher(bool placed, bool created, int given)
    {
        StoredPackage(StaticOnly());
        _applied = new AppliedPlan { ProjectId = 7, ChannelId = 70, ProjectCreated = created, PackageActionNames = ["Deploy package"] };

        await Service().PublishAsync(Command(), placed ? new PublishPlacement([41]) : null, CancellationToken.None);

        _ownership.Verify(o => o.GiveAsync(7, It.IsAny<CancellationToken>()), Times.Exactly(given));
        _ownership.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publish_WithAPlacement_DeploysToItsTargetsOnly_AndLeavesTheHostPortToThem(bool placed)
    {
        StoredPackage(StaticOnly());

        var command = Command();
        var previewed = new List<DeploymentRequestPayload>();

        _deployments.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).Callback<DeploymentRequestPayload, CancellationToken>((p, _) => previewed.Add(p)).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = true });

        if (placed) command.Inputs = new();

        await Service().PublishAsync(command, placed ? new PublishPlacement([41]) : null, CancellationToken.None);

        previewed.Single().SpecificMachineIds.ShouldBe(placed ? [41] : []);
        _deploymentCommands.Single().SpecificMachineIds.ShouldBe(placed ? ["41"] : []);
        _applications.Single().InputValues["hostPort"].ShouldBe(placed ? PlanInputs.AutomaticPort : "8080");
    }

    [Fact]
    public async Task Publish_WithoutAPlacement_StillNeedsAHostPort()
    {
        StoredPackage(StaticOnly());

        var command = Command();

        command.Inputs = new() { ["hostPort"] = PlanInputs.AutomaticPort };

        await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None));

        _deploymentCommands.ShouldBeEmpty();
    }

    [Fact]
    public async Task Publish_EverythingThatWrites_RunsInsideTheTransaction_AndTheDeploymentIsCreatedAfterIt()
    {
        StoredPackage(StaticOnly());

        var order = new List<string>();

        _data.Setup(d => d.RunInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>())).Returns(async (Func<CancellationToken, Task> work, CancellationToken token) =>
        {
            order.Add("begin");
            await work(token);
            order.Add("commit");
        });
        _applier.Setup(a => a.ApplyAsync(It.IsAny<PlanApplication>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("apply")).ReturnsAsync(_applied);
        _releases.Setup(r => r.CreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("release")).ReturnsAsync(new ReleaseCreatedEvent { Release = new ReleaseDto { Id = 700 } });
        _deployments.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("preview")).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = true });
        _deployments.Setup(d => d.CreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("deploy")).ReturnsAsync(new DeploymentCreatedEvent { TaskId = 1, Deployment = new DeploymentDto { Id = 2 } });

        await Service().PublishAsync(Command(), CancellationToken.None);

        order.ShouldBe(["begin", "apply", "release", "preview", "commit", "deploy"]);
    }

    [Fact]
    public async Task Publish_ARefusedPreview_IsAValidationFailure_AndNoDeploymentIsCreated()
    {
        StoredPackage(StaticOnly());
        _deployments.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = false, BlockingReasons = ["Environment 5 is not allowed by lifecycle 1 progression.", "No machine has the role web."] });

        var ex = await Should.ThrowAsync<Squid.Core.Services.DeploymentExecution.Exceptions.DeploymentValidationException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        ex.Message.ShouldContain("lifecycle");
        ex.Message.ShouldContain("No machine has the role web");
        _deployments.Verify(d => d.CreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Publish_ExistingRelease_GetsItsVariableSnapshotRefreshed_WhenAnInputChanged()
    {
        StoredPackage(StaticOnly());
        _applied.InputsChanged = true;
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555 });

        await Service().PublishAsync(Command(), CancellationToken.None);

        _releases.Verify(r => r.UpdateReleaseVariableAsync(It.Is<UpdateReleaseVariableCommand>(c => c.ReleaseId == 555), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Publish_PicksTheTopScoredRecipe_WhenNoneIsNamed()
    {
        StoredPackage(StaticAndDockerfile());

        (await Service().PublishAsync(Command(), CancellationToken.None)).RecipeKind.ShouldBe("dockerfile");
    }

    [Fact]
    public async Task Publish_AnExplicitKind_BeatsTheRanking_IgnoringCase()
    {
        StoredPackage(StaticAndDockerfile());

        (await Service().PublishAsync(Command("STATIC-site"), CancellationToken.None)).RecipeKind.ShouldBe("static-site");
    }

    [Fact]
    public async Task Publish_SquidYamlNamingARecipe_BeatsTheRanking()
    {
        var facts = StaticAndDockerfile();

        facts.Values[PackageFactKeys.SquidRecipe] = "static-site";
        StoredPackage(facts);

        (await Service().PublishAsync(Command(), CancellationToken.None)).RecipeKind.ShouldBe("static-site");
    }

    [Fact]
    public async Task Publish_AnExplicitKind_BeatsSquidYaml()
    {
        var facts = StaticAndDockerfile();

        facts.Values[PackageFactKeys.SquidRecipe] = "static-site";
        StoredPackage(facts);

        (await Service().PublishAsync(Command("dockerfile"), CancellationToken.None)).RecipeKind.ShouldBe("dockerfile");
    }

    // An app that is online keeps how it is made, unless somebody says otherwise. Between the recipes that were there before, the one that fits best is used as it always was.
    [Theory]
    [InlineData(null, "node", null, null, "build")]
    [InlineData("static-site", "node", null, null, "static-site")]
    [InlineData("static-site", "node", "build", null, "build")]
    [InlineData("static-site", "node", null, "build", "build")]
    [InlineData("build", "node", null, null, "build")]
    [InlineData("build", "node dockerfile", null, null, "build")]
    [InlineData("build", "node dockerfile", "dockerfile", null, "dockerfile")]
    [InlineData("build", "deno dockerfile", null, null, "dockerfile")] // what the refusal of the version before said to do
    [InlineData("build", "deno dockerfile", "build", null, null)]
    [InlineData("build", "deno dockerfile", null, "build", null)]
    [InlineData("build", "deno", null, null, null)]
    [InlineData("static-site", "deno dockerfile", null, null, "dockerfile")]
    [InlineData("static-site", "page dockerfile", null, null, "dockerfile")]
    [InlineData("gone", "node", null, null, "build")]
    public async Task AnAppThatIsOnline_ComesToTheBuildRecipe_OrLeavesIt_OnlyWhenItIsNamed(string used, string package, string named, string inSquidYaml, string expected)
    {
        var facts = package.StartsWith("page", StringComparison.Ordinal) ? StaticOnly() : RecipeFacts.Node(site: false);

        if (package.StartsWith("deno", StringComparison.Ordinal)) facts.Values[PackageFactKeys.NodePackageManager] = "deno"; // which Squid cannot build with

        if (package.EndsWith("dockerfile", StringComparison.Ordinal)) (facts.Values[PackageFactKeys.MarkerDockerfile], facts.Values[PackageFactKeys.DockerfileExposePort]) = ("true", "8080");
        if (inSquidYaml != null) facts.Values[PackageFactKeys.SquidRecipe] = inSquidYaml;

        StoredPackage(facts);
        if (used != null) _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, Json = new PublishedProjectMarker("Acme.Web", used, "").ToJson() });

        if (expected == null) (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(Command(named), CancellationToken.None))).Message.ShouldContain("deno");
        else (await Service().PublishAsync(Command(named), CancellationToken.None)).RecipeKind.ShouldBe(expected);
    }

    // From the project to the Dockerfile and back: the version an app has stays, also when a new one would get another.
    [Theory]
    [InlineData(null, null, "FROM node:24", "node 24")]
    [InlineData("node 22", null, "FROM node:22", "node 22")]
    [InlineData("node 22", ">=24", "FROM node:24", "node 24")]
    public async Task AnApp_IsBuiltWithTheVersionItHas_WhereTheProjectAllowsIt(string before, string asked, string image, string remembered)
    {
        var facts = RecipeFacts.Node(site: false);
        if (asked != null) facts.Values[PackageFactKeys.NodeEngines] = asked;

        StoredPackage(facts);
        _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, Json = (new PublishedProjectMarker("Acme.Web", "build", "") { Runtime = before }).ToJson() });

        await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Single().Plan.Build.Dockerfile.ShouldStartWith(image);
        _applications.Single().Runtime.ShouldBe(remembered);
    }

    [Fact]
    public async Task Publish_UnknownExplicitKind_ListsTheValidOnes()
    {
        StoredPackage(StaticOnly());

        var ex = await Should.ThrowAsync<PublishRecipeUnknownException>(() => Service().PublishAsync(Command("node"), CancellationToken.None));

        ex.Requested.ShouldBe("node");
        ex.ValidKinds.ShouldBe(["build", "dockerfile", "kubernetes-containers", "static-site"]);
        ex.Message.ShouldContain("static-site");
    }

    [Fact]
    public async Task Publish_SquidYamlNamingAnUnknownRecipe_IsReported_NotSilentlyIgnored()
    {
        var facts = StaticOnly();

        facts.Values[PackageFactKeys.SquidRecipe] = "kubernetes";
        StoredPackage(facts);

        var ex = await Should.ThrowAsync<PublishRecipeUnknownException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        ex.Requested.ShouldBe("kubernetes");
    }

    [Fact]
    public async Task Publish_NothingFits_NamesTheRecipesToChooseFrom()
    {
        StoredPackage(Facts((PackageFactKeys.FilesCount, "3")));

        var ex = await Should.ThrowAsync<PublishNoRecipeFitsException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        ex.ValidKinds.ShouldBe(["build", "dockerfile", "kubernetes-containers", "static-site"]);
        _applier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Publish_NothingFits_ButARecipeIsNamed_StillWorksWhenItCanRender()
    {
        StoredPackage(Facts((PackageFactKeys.FilesCount, "3")));

        (await Service().PublishAsync(Command("static-site"), CancellationToken.None)).RecipeKind.ShouldBe("static-site");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("AB12", true)]
    [InlineData("cd34", false)]
    public async Task AFileThatWasChosen_IsPublished_OrNothing(string chosen, bool isPublished)
    {
        StoredPackage(StaticOnly());
        var publish = () => Service().PublishAsync(Command(), new PublishPlacement([41], PackageSha256: chosen), CancellationToken.None);

        if (isPublished)
        {
            await publish();
            _applications.Count.ShouldBe(1);
            return;
        }

        (await Should.ThrowAsync<PublishPackageReplacedException>(publish)).ShouldSatisfyAllConditions(e => e.PackageId.ShouldBe("Acme.Web"), e => e.Version.ShouldBe("1.2.3"));
        _applier.VerifyNoOtherCalls();
    }

    // ── Values a build makes public ─────────────────────────────────────────

    private void StoredNodeProject(string environmentFile = "VITE_KEY=sk_live_abc123def456", params (string, string)[] more)
    {
        _packages.Setup(p => p.GetAsync(FeedId, "Acme.Web", "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var package = _publicValues.Package("Acme.Web", (".env", environmentFile));

            (package.SpaceId, package.Version, package.Facts) = (SpaceId, "1.2.3", PackageFactsJson.Serialize(RecipeFacts.Node(site: true, more)));

            return package;
        });
    }

    private static PublishPackageCommand Confirming(params string[] names)
    {
        var command = Command();
        (command.PackageSha256, command.ConfirmedPublicNames) = ("ab12", [.. names]);

        return command;
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task ABuildThatWouldMakeAPrivateValuePublic_IsPublishedOnlyOnAPersonsWord(bool personIsThere, bool isNamed, bool isPublished)
    {
        StoredNodeProject();
        _publicValues.PersonIsThere = personIsThere;

        var publish = () => Service().PublishAsync(isNamed ? Confirming("VITE_KEY") : Command(), CancellationToken.None);

        if (isPublished) await publish();
        else await Should.ThrowAsync<PublicValuesNotConfirmedException>(publish);

        (_applications.Count, _releaseCommands.Count, _publicValues.Stored.Rows.Count).ShouldBe(isPublished ? (1, 1, 1) : (0, 0, 0));
    }

    // Every other recipe takes the files as they are; what they hold is published as the person made it.
    [Fact]
    public async Task ARecipeThatBuildsNothing_AsksNothing()
    {
        StoredNodeProject(more: [RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")]);

        (await Service().PublishAsync(Command("dockerfile"), CancellationToken.None)).RecipeKind.ShouldBe("dockerfile");
    }

    [Fact]
    public async Task NamesReadFromAnotherFile_DoNotCount()
    {
        StoredNodeProject();
        _publicValues.PersonIsThere = true;

        var command = Confirming("VITE_KEY");
        command.PackageSha256 = "cd34";

        await Should.ThrowAsync<PublishPackageReplacedException>(() => Service().PublishAsync(command, CancellationToken.None));
        _publicValues.Stored.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task APreview_ShowsWhatBecomesPublic_AndConfirmsNothing()
    {
        StoredNodeProject("VITE_KEY=sk_live_abc123def456\nVITE_TITLE=Shop");
        PreviewsAsANewProject();
        _publicValues.PersonIsThere = true;

        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => Service().PreviewAsync(Command(), CancellationToken.None));

        var preview = await Service().PreviewAsync(Confirming("VITE_KEY"), CancellationToken.None);

        preview.Build.PublicValues.Select(v => (v.Name, v.File, v.LooksPrivate, v.Confirmed)).ShouldBe([("VITE_KEY", ".env", true, false), ("VITE_TITLE", ".env", false, false)]);
        System.Text.Json.JsonSerializer.Serialize(preview).ShouldNotContain("sk_live");
        _publicValues.Stored.Rows.ShouldBeEmpty();
        _publicValues.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task Publish_PackageNeverInspected_SaysSo()
    {
        StoredPackage(null);

        await Should.ThrowAsync<PublishFactsMissingException>(() => Service().PublishAsync(Command(), CancellationToken.None));
        _applier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Publish_UnknownVersion_IsNotFound()
    {
        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => Service().PublishAsync(Command(), CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task Publish_BadHostPort_IsRefused_BeforeAnythingIsWritten(int port)
    {
        StoredPackage(StaticOnly());

        var ex = await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(Command(hostPort: port), CancellationToken.None));

        ex.Input.ShouldBe("hostPort");
        _applier.VerifyNoOtherCalls();
        _releases.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Publish_DockerfileWithoutAKnownPort_IsRefused_BeforeAnythingIsWritten()
    {
        StoredPackage(Facts((PackageFactKeys.MarkerDockerfile, "true")));

        var ex = await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        ex.Input.ShouldBe("containerPort");
        _applier.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Publish_NoTargetRole_IsRefused(string role)
    {
        StoredPackage(StaticOnly());

        var command = Command();

        command.TargetRoles = role == null ? new List<string>() : [role];

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None))).Input.ShouldBe("targetRoles");
    }

    [Fact]
    public async Task Publish_RolesAreTrimmedAndDeduplicated_AndACommaIsRefused()
    {
        StoredPackage(StaticOnly());

        var command = Command();

        command.TargetRoles = [" web ", "WEB", "edge"];

        await Service().PublishAsync(command, CancellationToken.None);

        _applications.Single().Plan.Steps[0].TargetRoles.ShouldBe(["web", "edge"]);

        command.TargetRoles = ["a,b"];

        await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None));
    }

    [Fact]
    public async Task Publish_AVersionPublishedTwice_ReusesItsRelease_WhenTheProcessDidNotChange()
    {
        StoredPackage(StaticOnly());
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555 });

        var result = await Service().PublishAsync(Command(), CancellationToken.None);

        result.ReleaseId.ShouldBe(555);
        _releases.Verify(r => r.CreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        _deploymentCommands.Single().ReleaseId.ShouldBe(555);
    }

    [Fact]
    public async Task Publish_TellsTheApplierWhichVersionIsPublished_SoAPromotionCanLeaveTheProcessAlone()
    {
        StoredPackage(StaticOnly());

        await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Single().PackageVersion.ShouldBe("1.2.3");
    }

    [Fact]
    public async Task Publish_UsesTheStoredCanonicalPackageIdAndVersion()
    {
        var package = new BuiltInPackage { SpaceId = SpaceId, FeedId = FeedId, PackageId = "Acme.Web", Version = "1.2.3", Facts = PackageFactsJson.Serialize(StaticOnly()) };

        _packages.Setup(p => p.GetAsync(FeedId, "acme.web", "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(package);

        var command = Command();

        command.PackageId = "acme.web";

        await Service().PublishAsync(command, CancellationToken.None);

        _applications.Single().PackageId.ShouldBe("Acme.Web");
        _releaseCommands.Single().SelectedPackages.Single().PackageReferenceName.ShouldBe("Acme.Web");
    }
}
