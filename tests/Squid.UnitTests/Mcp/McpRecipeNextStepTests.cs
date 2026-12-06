using System.Linq;
using Squid.Api.Mcp;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Mcp;

/// <summary>The line an agent reads after the recipe recommendations: the recipe to publish with and each input it asks for, or why none can be used.</summary>
public class McpRecipeNextStepTests
{
    private static readonly PlanInput Image = new() { Name = PlanInputNames.Image, Description = "Build and push it", Type = PlanInputType.ContainerImage };

    private static RecipeCandidate Candidate(string kind, bool? runs, params PlanInput[] inputs) => new() { Kind = kind, Inputs = inputs.ToList(), RunsInEnvironment = runs, TargetKinds = [ActionTargetKind.KubernetesAgent], EnvironmentMismatch = runs == false ? $"{kind} needs another kind." : null };

    private static RecipeRecommendationsDto Recommended(int? environmentId, params RecipeCandidate[] candidates) => new() { Inspected = true, EnvironmentId = environmentId, Selection = new RecipeSelection { Candidates = candidates.ToList() } };

    [Fact]
    public void TheFirstRecipeThatRunsInTheEnvironment_IsNamed_WithEachInputAndHowToGetIt()
    {
        var nextStep = McpNextSteps.ForRead(Recommended(7, Candidate("dockerfile", false), Candidate("kubernetes-containers", true, Image)));

        nextStep.ShouldBe("Publish with squid_plan_publish, recipeKind \"kubernetes-containers\" and inputs image: Build and push it.");
    }

    [Fact]
    public void WithoutAnEnvironment_TheBestRecipeIsNamed_AndTheAgentIsToldToPassOne()
    {
        McpNextSteps.ForRead(Recommended(null, Candidate("static-site", null))).ShouldBe("Publish with squid_plan_publish, recipeKind \"static-site\". Pass environmentId to check the recipes against the targets of the environment you publish to.");
    }

    [Fact]
    public void ARecipeWithAProblem_IsSkipped()
    {
        var broken = Candidate("dockerfile", true);

        broken.Problem = "no EXPOSE";

        McpNextSteps.ForRead(Recommended(7, broken, Candidate("kubernetes-containers", true, Image))).ShouldStartWith("Publish with squid_plan_publish, recipeKind \"kubernetes-containers\"");
    }

    [Fact]
    public void NoRecipeRunsInTheEnvironment_SaysWhy_AndNotToChangeTargetsUnasked()
    {
        var nextStep = McpNextSteps.ForRead(Recommended(7, Candidate("dockerfile", false)));

        nextStep.ShouldBe("No recipe runs in this environment: dockerfile needs another kind. Add a target of a kind a recipe runs on, or publish to another environment; do not change targets unasked.");
    }

    [Fact]
    public void ARecipeSquidYamlPins_IsNamedAsPinned_SoTheOrderIsNotReadAsTheRanking()
    {
        var recommendations = Recommended(7, Candidate("dockerfile", false), Candidate("kubernetes-containers", true, Image));

        recommendations.Selection.RequestedKind = "dockerfile";

        McpNextSteps.ForRead(recommendations).ShouldEndWith("recipeKind \"kubernetes-containers\" and inputs image: Build and push it. squid.yaml pins the recipe 'dockerfile', so it is listed first whatever its score or where it runs; pass recipeKind to use another.");
        McpNextSteps.ForRead(Recommended(7, Candidate("dockerfile", false))).ShouldNotContain("pins");
    }

    [Theory]
    [InlineData(false, null, "pushed before packages were inspected")]
    [InlineData(true, "helm", "names the recipe 'helm', which does not exist")]
    [InlineData(true, null, "No recipe can render a plan")]
    public void NothingToPublishWith_SaysWhy(bool inspected, string unknownRecipe, string expected)
    {
        var recommendations = new RecipeRecommendationsDto { Inspected = inspected, Selection = new RecipeSelection { UnknownRecipe = unknownRecipe } };

        McpNextSteps.ForRead(recommendations).ShouldContain(expected);
    }
}
