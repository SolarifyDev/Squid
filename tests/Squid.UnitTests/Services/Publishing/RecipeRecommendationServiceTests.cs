using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The recommendations of a stored version: the facts it was scored on and the recipes that fit, best first, each with the inputs its own plan declares.</summary>
public class RecipeRecommendationServiceTests
{
    private const int SpaceId = 3;
    private const int FeedId = 9;

    private readonly Mock<IBuiltInFeedLocator> _feeds = new();
    private readonly Mock<IBuiltInPackageDataProvider> _packages = new();

    public RecipeRecommendationServiceTests()
    {
        _feeds.Setup(f => f.GetAsync(SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalFeed { Id = FeedId });
    }

    private RecipeRecommendationService Service() => new(_feeds.Object, _packages.Object, new DeployRecipeRegistry([new StaticSiteRecipe(), new DockerfileRecipe()]));

    private static GetRecipeRecommendationsRequest Request(string version = "1.2.3") => new() { SpaceId = SpaceId, PackageId = "Acme.Web", Version = version };

    private void Stored(params (string Key, string Value)[] facts)
    {
        var values = new PackageFacts();

        foreach (var (key, value) in facts) values.Values[key] = value;

        _packages.Setup(p => p.GetAsync(FeedId, "Acme.Web", "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new BuiltInPackage { SpaceId = SpaceId, FeedId = FeedId, PackageId = "Acme.Web", Version = "1.2.3", Facts = facts.Length == 0 ? null : PackageFactsJson.Serialize(values) });
    }

    [Fact]
    public async Task EachRecipe_CarriesTheInputsItsPlanDeclares_BestFirst()
    {
        Stored((PackageFactKeys.MarkerIndexHtml, "true"), (PackageFactKeys.MarkerIndexHtmlDir, "."), (PackageFactKeys.MarkerDockerfile, "true"), (PackageFactKeys.DockerfileExposePort, "8080"));

        var recommended = await Service().GetAsync(Request(), CancellationToken.None);

        recommended.Inspected.ShouldBeTrue();
        recommended.Facts.Values[PackageFactKeys.DockerfileExposePort].ShouldBe("8080");
        recommended.Selection.Candidates.Select(c => c.Kind).ShouldBe(["dockerfile", "static-site"]);
        recommended.Selection.Candidates.ShouldAllBe(c => c.Problem == null && c.Inputs.Single().Name == PlanInputNames.HostPort && c.Inputs.Single().Type == PlanInputType.TcpPort);
    }

    [Fact]
    public async Task ARecipeThatCannotRenderForThePackage_SaysWhy_InsteadOfItsInputs()
    {
        Stored((PackageFactKeys.MarkerDockerfile, "true"));

        var candidate = (await Service().GetAsync(Request(), CancellationToken.None)).Selection.Candidates.ShouldHaveSingleItem();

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
        broken.Setup(r => r.Match(It.IsAny<PackageFacts>())).Returns(new RecipeMatch { Score = 99, Reasons = ["always"] });
        broken.Setup(r => r.RenderAsync(It.IsAny<RecipeRenderContext>(), It.IsAny<CancellationToken>())).ThrowsAsync(new NullReferenceException("internal detail"));

        var service = new RecipeRecommendationService(_feeds.Object, _packages.Object, new DeployRecipeRegistry([broken.Object, new StaticSiteRecipe()]));
        var candidates = (await service.GetAsync(Request(), CancellationToken.None)).Selection.Candidates;

        (candidates[0].Kind, candidates[0].Problem, candidates[0].Inputs.Count).ShouldBe(("broken", RecipeRecommendationService.CouldNotRender, 0));
        candidates[0].Problem.ShouldNotContain("internal detail");
        candidates[1].Inputs.Single().Name.ShouldBe(PlanInputNames.HostPort);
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
