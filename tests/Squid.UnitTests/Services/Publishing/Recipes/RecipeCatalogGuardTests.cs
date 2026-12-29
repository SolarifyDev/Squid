using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.Kubernetes;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>
/// Every recipe in Squid.Core, found by reflection so a new one cannot be forgotten, rendered over its fixture packages: each plan passes the step validator as an
/// AI agent's step would (JSON schemas included), each action builds an execution intent through the real handler, and the plan produces exactly the action
/// types and inputs the recipe declares, on target kinds every produced type accepts. Every input type a recipe can declare is one publishing checks.
/// </summary>
public class RecipeCatalogGuardTests
{
    /// <summary>The packages each recipe is rendered over: a new recipe needs its own here, or <see cref="EveryRecipe_HasFixturePackages_ThatItFits"/> fails.</summary>
    private static readonly IReadOnlyDictionary<string, PackageFacts[]> Fixtures = new Dictionary<string, PackageFacts[]>
    {
        [DockerfileRecipe.RecipeKind] =
        [
            RecipeFacts.Of(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")),
            RecipeFacts.Of(RecipeFacts.Dockerfile(), RecipeFacts.Root("app"), (PackageFactKeys.SquidRunPort, "3000"), (PackageFactKeys.SquidHealthPath, "healthz"))
        ],
        [StaticSiteRecipe.RecipeKind] =
        [
            RecipeFacts.Of(RecipeFacts.Static(), RecipeFacts.StaticDir(".")),
            RecipeFacts.Of(RecipeFacts.Static(), RecipeFacts.StaticDir("dist"), RecipeFacts.Root("site"), RecipeFacts.Dockerfile())
        ],
        [BuildRecipe.RecipeKind] =
        [
            RecipeFacts.Node(site: true),
            RecipeFacts.Node(site: false, RecipeFacts.Root("app"), (PackageFactKeys.SquidHealthPath, "healthz"))
        ],
        [KubernetesContainersRecipe.RecipeKind] =
        [
            RecipeFacts.Of(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")),
            RecipeFacts.Of(RecipeFacts.Dockerfile(), (PackageFactKeys.SquidRunPort, "3000"), (PackageFactKeys.DockerfileExposePort, "8080")),
            RecipeFacts.Of(RecipeFacts.Dockerfile())
        ]
    };

    /// <summary>A valid value of every input type, as a person or agent would give it: a new type needs one here, or <see cref="EveryInputType_IsOnePublishingChecks"/> fails.</summary>
    private static readonly IReadOnlyDictionary<PlanInputType, string> ValidInputs = new Dictionary<PlanInputType, string>
    {
        [PlanInputType.TcpPort] = "8080",
        [PlanInputType.ContainerImage] = "registry.example.com/shop:1.2.0",
        [PlanInputType.KubernetesNamespace] = "apps",
        [PlanInputType.HttpPath] = "/healthz",
        [PlanInputType.ContainerFolder] = "/app/data",
        [PlanInputType.DatabaseKind] = "postgresql",
        [PlanInputType.VariableName] = "DATABASE_URL"
    };

    internal static IReadOnlyList<IDeployRecipe> Recipes() => typeof(IDeployRecipe).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IDeployRecipe).IsAssignableFrom(t))
        .Select(t => (IDeployRecipe)Activator.CreateInstance(t))
        .ToList();

    public static TheoryData<string, int> RecipeFixtures()
    {
        var data = new TheoryData<string, int>();

        foreach (var (kind, fixtures) in Fixtures)
            for (var i = 0; i < fixtures.Length; i++) data.Add(kind, i);

        return data;
    }

    public static TheoryData<string> RecipeKinds()
    {
        var data = new TheoryData<string>();

        foreach (var recipe in Recipes()) data.Add(recipe.Kind);

        return data;
    }

    [Fact]
    public void EveryRecipe_HasFixturePackages_ThatItFits()
    {
        Recipes().Select(r => r.Kind).ShouldBe(Fixtures.Keys, ignoreOrder: true, "every recipe in Squid.Core is rendered over fixture packages here");

        foreach (var (kind, fixtures) in Fixtures)
            fixtures.ShouldAllBe(f => Recipe(kind).Match(f).Score > 0, kind);
    }

    [Theory]
    [MemberData(nameof(RecipeFixtures))]
    public async Task RenderedPlan_PassesTheValidator_AsAnAiAgentsStep(string kind, int fixture)
    {
        foreach (var action in Actions(await RenderAsync(kind, fixture)))
        {
            var errors = ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), [AsApplied(action)], "Step.Actions");

            errors.ShouldBeEmpty($"{kind} #{fixture} {action.Name}: {string.Join("; ", errors.Select(e => $"{e.Field}: {e.Message}"))}");
        }
    }

    [Theory]
    [MemberData(nameof(RecipeFixtures))]
    public async Task RenderedPlan_BuildsAnExecutionIntent_ThroughTheRealHandler(string kind, int fixture)
    {
        foreach (var action in Actions(await RenderAsync(kind, fixture)))
        {
            var model = AsApplied(action);
            var dto = new DeploymentActionDto { Name = model.Name, ActionType = model.ActionType, Properties = model.Properties.Select(p => new DeploymentActionPropertyDto { PropertyName = p.PropertyName, PropertyValue = p.PropertyValue }).ToList() };
            var handler = ActionTypeValidationGuardTests.RealHandler(action.ActionType);

            handler.CanHandle(dto).ShouldBeTrue();

            var intent = await handler.DescribeIntentAsync(ActionTypeValidationGuardTests.DeployContext(dto), CancellationToken.None);

            intent.ShouldNotBeNull($"{kind} #{fixture} {action.Name}");
            intent.Name.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Theory]
    [MemberData(nameof(RecipeFixtures))]
    public async Task RenderedPlan_ProducesExactlyTheDeclaredActionTypesAndInputs(string kind, int fixture)
    {
        var plan = await RenderAsync(kind, fixture);
        var declaration = Recipe(kind).Declaration;

        Actions(plan).Select(a => a.ActionType).Distinct().ShouldBe(declaration.ActionTypes, ignoreOrder: true);
        plan.Inputs.Select(Shape).ShouldBe(declaration.Inputs.Select(Shape));
    }

    [Theory]
    [MemberData(nameof(RecipeFixtures))]
    public async Task ARecipe_AsksForTheAppsVariables_ExactlyWhenItSaysItPassesThem(string kind, int fixture)
    {
        var context = RecipeFacts.Context(Fixtures[kind][fixture]);
        context.PassesVariables = true;

        var plan = await Recipe(kind).RenderAsync(context, CancellationToken.None);

        Actions(plan).Any(a => a.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptVariablesFilePrefix) == AppVariableNames.Prefix).ShouldBe(Recipe(kind).Declaration.PassesVariables, "publishing refuses an app with variables only by what the recipe declares");
    }

    [Theory]
    [MemberData(nameof(RecipeFixtures))]
    public async Task ARecipe_KeepsAFolder_ExactlyWhenItAsksForOne(string kind, int fixture)
    {
        var context = RecipeFacts.Context(Fixtures[kind][fixture]);
        context.KeepsFiles = true;

        var keeping = DeploymentPlanFingerprint.Of(await Recipe(kind).RenderAsync(context, CancellationToken.None));

        (keeping != DeploymentPlanFingerprint.Of(await RenderAsync(kind, fixture))).ShouldBe(Recipe(kind).Declaration.Inputs.Any(i => i.Name == PlanInputNames.KeepFolder), "publishing refuses a folder only by what the recipe declares");
    }

    // A release is asked about public values by what the recipe declares, long before a plan is rendered.
    [Theory]
    [MemberData(nameof(RecipeFixtures))]
    public async Task ARecipe_SaysThatItBuilds_ExactlyWhenItsPlanDoes(string kind, int fixture) => ((await RenderAsync(kind, fixture)).Build != null).ShouldBe(Recipe(kind).Declaration.Builds);

    [Theory]
    [MemberData(nameof(RecipeKinds))]
    public void DeclaredTargetKinds_AreTargetsEveryProducedActionTypeRunsOn(string kind)
    {
        var declaration = Recipe(kind).Declaration;

        declaration.TargetKinds.ShouldNotBeEmpty(kind);
        declaration.TargetKinds.ShouldNotContain(ActionTargetKind.Server, "a published app runs on deployment targets, never on the Squid server");
        declaration.TargetKinds.Distinct().Count().ShouldBe(declaration.TargetKinds.Count);

        foreach (var type in declaration.ActionTypes)
        {
            var spec = ActionTypeCatalog.Spec(type);

            spec.Status.ShouldBe(ActionTypeStatus.Supported, type);
            declaration.TargetKinds.ShouldAllBe(k => spec.TargetKinds.Contains(k), $"{kind}: {type} runs on {string.Join(", ", spec.TargetKinds)}");
        }
    }

    [Theory]
    [MemberData(nameof(RecipeKinds))]
    public void DeclaredInputs_AreEachOfATypePublishingChecks(string kind)
    {
        Recipe(kind).Declaration.Inputs.ShouldAllBe(i => ValidInputs.ContainsKey(i.Type) && !string.IsNullOrWhiteSpace(i.Name) && !string.IsNullOrWhiteSpace(i.Description), kind);
    }

    [Fact]
    public void EveryInputType_IsOnePublishingChecks()
    {
        Enum.GetValues<PlanInputType>().ShouldBe(ValidInputs.Keys, ignoreOrder: true, "every input type has a valid value here");

        foreach (var (type, value) in ValidInputs)
        {
            var plan = new DeploymentPlan { Inputs = [new PlanInput { Name = "x", Description = "x", Type = type }] };

            PlanInputs.Validate(plan, new Dictionary<string, string> { ["x"] = value })["x"].ShouldBe(value, type.ToString());
            Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(plan, new Dictionary<string, string>()), type.ToString());
        }
    }

    // What DeploymentPlanApplier saves for a plan action: its properties, plus the built-in feed and package id when it deploys the package.
    internal static CreateOrUpdateDeploymentActionModel AsApplied(PlanAction action)
    {
        var properties = action.Properties.Select(p => new ActionPropertyModel { PropertyName = p.Key, PropertyValue = p.Value }).ToList();

        if (action.Package != null) properties.AddRange([new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = "1" }, new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageId, PropertyValue = action.Package.PackageId }]);

        return new CreateOrUpdateDeploymentActionModel { Name = action.Name, ActionType = action.ActionType, Properties = properties };
    }

    private static IDeployRecipe Recipe(string kind) => Recipes().Single(r => r.Kind == kind);

    private static Task<DeploymentPlan> RenderAsync(string kind, int fixture) => Recipe(kind).RenderAsync(RecipeFacts.Context(Fixtures[kind][fixture]), CancellationToken.None);

    private static IEnumerable<PlanAction> Actions(DeploymentPlan plan) => plan.Steps.SelectMany(s => s.Actions);

    private static (string, string, PlanInputType, bool, bool) Shape(PlanInput input) => (input.Name, input.Description, input.Type, input.Secret, input.Optional);
}
