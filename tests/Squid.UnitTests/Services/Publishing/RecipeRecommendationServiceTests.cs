using System.Text.Json;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.Kubernetes;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>
/// The recommendations of a stored version: the facts it was scored on and the recipes that fit, best first, each with the inputs its own plan declares and
/// what it declares it produces; given an environment, each says whether a target there runs it, and those that run there come first.
/// </summary>
public class RecipeRecommendationServiceTests
{
    private const int SpaceId = 3;
    private const int FeedId = 9;

    private readonly Mock<IBuiltInFeedLocator> _feeds = new();
    private readonly Mock<IBuiltInPackageDataProvider> _packages = new();
    private readonly Mock<IEnvironmentDataProvider> _environments = new();
    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly Mock<IAuthorizationService> _authorization = new();
    private readonly Mock<ICurrentUser> _currentUser = new();

    public RecipeRecommendationServiceTests()
    {
        _feeds.Setup(f => f.GetAsync(SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalFeed { Id = FeedId });
        _currentUser.Setup(u => u.Id).Returns(42);
        _authorization.Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(PermissionCheckResult.Authorized());
    }


    private RecipeRecommendationService Service() => Service(new StaticSiteRecipe(), new DockerfileRecipe(), new KubernetesContainersRecipe());

    private RecipeRecommendationService Service(params IDeployRecipe[] recipes) => new(_feeds.Object, _packages.Object, new DeployRecipeRegistry(recipes), new EnvironmentTargetKindReader(_environments.Object, _machines.Object, _authorization.Object, _currentUser.Object), new PublicValueChecks.PublicValueTestSupport().Guard);

    private static GetRecipeRecommendationsRequest Request(string version = "1.2.3", int? environmentId = null) => new() { SpaceId = SpaceId, PackageId = "Acme.Web", Version = version, EnvironmentId = environmentId };

    // The environment and its enabled targets, each with the communication style its endpoint names, plus a target of another space that is never counted.
    private void Environment(int id, string name, params string[] styles)
    {
        var targets = styles.Select((style, i) => new Machine { Id = i + 1, SpaceId = SpaceId, Endpoint = $$"""{"CommunicationStyle":"{{style}}"}""" }).ToList();

        _environments.Setup(e => e.GetEnvironmentByIdInSpaceAsync(id, SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Id = id, Name = name, SpaceId = SpaceId });
        _machines.Setup(m => m.GetMachinesByFilterAsync(It.Is<HashSet<int>>(ids => ids.SetEquals(new[] { id })), It.Is<HashSet<string>>(roles => roles.Count == 0), It.IsAny<CancellationToken>())).ReturnsAsync(targets.Append(new Machine { Id = 99, SpaceId = SpaceId + 1, Endpoint = """{"CommunicationStyle":"Ssh"}""" }).ToList());
    }

    private void Dockerfile() => Stored((PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"));

    private void Stored(params (string Key, string Value)[] facts)
    {
        var values = new PackageFacts();

        foreach (var (key, value) in facts) values.Values[key] = value;

        _packages.Setup(p => p.GetAsync(FeedId, "Acme.Web", "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new BuiltInPackage { SpaceId = SpaceId, FeedId = FeedId, PackageId = "Acme.Web", Version = "1.2.3", Facts = facts.Length == 0 ? null : PackageFactsJson.Serialize(values) });
    }

    // Where a person sees them first: before anything is published, with what they already confirmed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatABuildMakesPublic_IsSaidWithItsRecipe_OrWhyItIsNotKnown(bool isKnown)
    {
        var package = new PublicValueChecks.PublicValueTestSupport().Package("Acme.Web", (".env", "VITE_KEY=sk_live_abc123def456"));

        package.Facts = PackageFactsJson.Serialize(Recipes.RecipeFacts.Node(site: true));
        if (!isKnown) package.PublicValues = null;

        _packages.Setup(p => p.GetAsync(FeedId, "Acme.Web", "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(package);

        var build = (await Service(new Squid.Core.Services.Publishing.Recipes.Build.BuildRecipe([new NodeBuild()])).GetAsync(Request(), CancellationToken.None)).Selection.Candidates.Single();

        build.Build.PublicValues.Select(v => (v.Name, v.LooksPrivate, v.Confirmed)).ShouldBe(isKnown ? [("VITE_KEY", true, false)] : []);
        if (isKnown) build.Problem.ShouldBeNull();
        else build.Problem.ShouldContain("Upload the same files again");
    }

    [Fact]
    public async Task EachRecipe_CarriesTheInputsItsPlanDeclares_BestFirst()
    {
        Stored((PackageFactKeys.MarkerIndexHtml, "true"), (PackageFactKeys.MarkerIndexHtmlDir, "."), (PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"));

        var recommended = await Service().GetAsync(Request(), CancellationToken.None);

        recommended.Inspected.ShouldBeTrue();
        recommended.Facts.Values[PackageFactKeys.DockerfileExposePort].ShouldBe("8080");
        recommended.Selection.Candidates.Select(c => c.Kind).ShouldBe(["dockerfile", "kubernetes-containers", "static-site"]);
        recommended.Selection.Candidates.Where(c => c.Kind != KubernetesContainersRecipe.RecipeKind).ShouldAllBe(c => c.Problem == null && c.Inputs.Single(i => !i.Optional).Name == PlanInputNames.HostPort && c.Inputs.Single(i => !i.Optional).Type == PlanInputType.TcpPort);
        recommended.Selection.Candidates.Single(c => c.Kind == KubernetesContainersRecipe.RecipeKind).Inputs.Select(i => i.Type).ShouldBe([PlanInputType.ContainerImage, PlanInputType.KubernetesNamespace]);
    }

    [Fact]
    public async Task EachRecipe_SaysTheActionTypesAndTargetKindsItDeclares_AndWithoutAnEnvironmentNothingAboutOne()
    {
        Dockerfile();

        var recommended = await Service().GetAsync(Request(), CancellationToken.None);
        var kubernetes = recommended.Selection.Candidates.Single(c => c.Kind == KubernetesContainersRecipe.RecipeKind);
        var docker = recommended.Selection.Candidates.Single(c => c.Kind == DockerfileRecipe.RecipeKind);

        kubernetes.ActionTypes.ShouldBe(["Squid.KubernetesDeployContainers"]);
        kubernetes.TargetKinds.ShouldBe([ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent]);
        docker.ActionTypes.ShouldBe(["Squid.TentaclePackage", "Squid.Script"]);
        docker.TargetKinds.ShouldBe([ActionTargetKind.Ssh, ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling]);
        docker.PassesVariables.ShouldBe(true);
        kubernetes.PassesVariables.ShouldBeNull("left out of the answer, which stays as it was for a recipe that takes none");
        JsonSerializer.Serialize(kubernetes).ShouldNotContain("PassesVariables");
        recommended.Selection.Candidates.ShouldAllBe(c => c.RunsInEnvironment == null && c.EnvironmentMismatch == null);
        (recommended.EnvironmentId, recommended.EnvironmentTargetKinds.Count).ShouldBe((null, 0));
        _machines.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task InAnEnvironmentWithOnlyAKubernetesAgent_TheKubernetesRecipeComesFirst_AndTheDockerHostRecipeSaysWhyNot()
    {
        Dockerfile();
        Environment(7, "staging", "KubernetesAgent");

        var recommended = await Service().GetAsync(Request(environmentId: 7), CancellationToken.None);
        var candidates = recommended.Selection.Candidates;

        candidates.Select(c => (c.Kind, c.RunsInEnvironment)).ShouldBe([("kubernetes-containers", (bool?)true), ("dockerfile", false)]);
        candidates[0].EnvironmentMismatch.ShouldBeNull();
        candidates[1].EnvironmentMismatch.ShouldBe("The recipe runs on Ssh, TentacleListening, TentaclePolling targets, but environment 'staging' has only KubernetesAgent targets.");
        recommended.EnvironmentId.ShouldBe(7);
        recommended.EnvironmentTargetKinds.ShouldBe([ActionTargetKind.KubernetesAgent]);
    }

    [Fact]
    public async Task InAnEnvironmentWithBothKinds_TheScoreOrderStands()
    {
        Dockerfile();
        Environment(7, "staging", "TentaclePolling", "KubernetesApi", "TentaclePolling");

        var recommended = await Service().GetAsync(Request(environmentId: 7), CancellationToken.None);

        recommended.Selection.Candidates.Select(c => (c.Kind, c.RunsInEnvironment)).ShouldBe([("dockerfile", (bool?)true), ("kubernetes-containers", true)]);
        recommended.EnvironmentTargetKinds.ShouldBe(new[] { ActionTargetKind.TentaclePolling, ActionTargetKind.KubernetesApi }.Order().ToList(), "distinct, in the enum's order; the target of another space is not counted");
    }

    [Fact]
    public async Task InAnEnvironmentWithNoTargets_EveryRecipeSaysSo()
    {
        Dockerfile();
        Environment(7, "empty");

        var candidates = (await Service().GetAsync(Request(environmentId: 7), CancellationToken.None)).Selection.Candidates;

        candidates.Select(c => c.Kind).ShouldBe(["dockerfile", "kubernetes-containers"]);
        candidates.ShouldAllBe(c => c.RunsInEnvironment == false && c.EnvironmentMismatch.EndsWith("but environment 'empty' has no enabled targets."));
    }

    // squid.yaml names the recipe: it stays first, wherever it runs.
    [Fact]
    public async Task TheRecipeSquidYamlNames_StaysFirst_EvenWhereItDoesNotRun()
    {
        Stored((PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"), (PackageFactKeys.SquidRecipe, "dockerfile"));
        Environment(7, "staging", "KubernetesAgent");

        var candidates = (await Service().GetAsync(Request(environmentId: 7), CancellationToken.None)).Selection.Candidates;

        candidates.Select(c => (c.Kind, c.RunsInEnvironment)).ShouldBe([("dockerfile", (bool?)false), ("kubernetes-containers", true)]);
    }

    // An environment the caller may not see, or whose targets it may not see, is answered as one that does not exist: nothing tells the two apart.
    [Theory]
    [InlineData(Permission.EnvironmentView)]
    [InlineData(Permission.MachineView)]
    public async Task AnEnvironmentTheCallerMayNotView_IsNotFound_LikeOneThatDoesNotExist(Permission denied)
    {
        Dockerfile();
        Environment(7, "production", "KubernetesAgent");
        _authorization.Setup(a => a.CheckPermissionAsync(It.Is<PermissionCheckRequest>(r => r.Permission == denied && r.SpaceId == SpaceId && r.UserId == 42 && r.Targets.Single().EnvironmentId == 7), It.IsAny<CancellationToken>())).ReturnsAsync(PermissionCheckResult.Denied("not in your scope"));

        var forbidden = await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => Service().GetAsync(Request(environmentId: 7), CancellationToken.None));
        var missing = await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => Service().GetAsync(Request(environmentId: 404), CancellationToken.None));

        forbidden.Message.ShouldBe(missing.Message.Replace("404", "7"));
        _machines.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnInternalCaller_SeesEveryEnvironment()
    {
        Dockerfile();
        Environment(7, "staging", "KubernetesAgent");
        _currentUser.Setup(u => u.IsInternal).Returns(true);
        _authorization.Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(PermissionCheckResult.Denied("no"));

        (await Service().GetAsync(Request(environmentId: 7), CancellationToken.None)).EnvironmentTargetKinds.ShouldBe([ActionTargetKind.KubernetesAgent]);
    }

    [Fact]
    public async Task AnEnvironmentNotInTheSpace_IsNotFound()
    {
        Dockerfile();

        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => Service().GetAsync(Request(environmentId: 404), CancellationToken.None));
    }

    [Fact]
    public async Task ARecipeThatCannotRenderForThePackage_SaysWhy_InsteadOfItsInputs()
    {
        Stored((PackageFactKeys.MarkerDockerfile, "true"));

        var candidate = (await Service(new DockerfileRecipe()).GetAsync(Request(), CancellationToken.None)).Selection.Candidates.ShouldHaveSingleItem();

        candidate.Kind.ShouldBe("dockerfile");
        candidate.Inputs.ShouldBeEmpty();
        candidate.Problem.ShouldContain("the Dockerfile has no EXPOSE");
    }

    [Fact]
    public async Task ARecipeThatFails_IsReportedAsItsProblem_AndTheOthersAreStillAnswered()
    {
        Stored((PackageFactKeys.MarkerIndexHtml, "true"), (PackageFactKeys.MarkerIndexHtmlDir, "."), (PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"));

        var broken = new Mock<IDeployRecipe>();

        broken.Setup(r => r.Kind).Returns("broken");
        broken.Setup(r => r.Declaration).Returns(new RecipeDeclaration());
        broken.Setup(r => r.Match(It.IsAny<PackageFacts>())).Returns(new RecipeMatch { Score = 99, Reasons = ["always"] });
        broken.Setup(r => r.RenderAsync(It.IsAny<RecipeRenderContext>(), It.IsAny<CancellationToken>())).ThrowsAsync(new NullReferenceException("internal detail"));

        var service = Service(broken.Object, new StaticSiteRecipe());
        var candidates = (await service.GetAsync(Request(), CancellationToken.None)).Selection.Candidates;

        (candidates[0].Kind, candidates[0].Problem, candidates[0].Inputs.Count).ShouldBe(("broken", RecipeRecommendationService.CouldNotRender, 0));
        candidates[0].Problem.ShouldNotContain("internal detail");
        candidates[1].Inputs.Single(i => !i.Optional).Name.ShouldBe(PlanInputNames.HostPort);
    }

    [Fact]
    public async Task AVersionNeverInspected_SaysSo()
    {
        Stored();

        var recommended = await Service().GetAsync(Request(), CancellationToken.None);

        (recommended.Inspected, recommended.Selection.Candidates.Count).ShouldBe((false, 0));
    }

    [Fact]
    public async Task AnUnknownVersion_IsNotFound()
    {
        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => Service().GetAsync(Request("9.9.9"), CancellationToken.None));
    }
}
