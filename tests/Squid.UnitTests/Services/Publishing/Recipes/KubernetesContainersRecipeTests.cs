using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.Kubernetes;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Core.VariableSubstitution;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>
/// A Dockerfile app on Kubernetes: one containers step that runs the image the environment's <c>image</c> input names, with its port and a ClusterIP Service when
/// the port is known, named per project and environment and deployed to the environment's namespace input or the target's own. It ranks below the Dockerfile
/// recipe, so a publish that names no recipe chooses as before. The deploy-time behaviour is checked through the real variable substitution, YAML generator and handler.
/// </summary>
public class KubernetesContainersRecipeTests
{
    private const string Containers = "Squid.Action.KubernetesContainers.Containers";
    private const string DeploymentName = "Squid.Action.KubernetesContainers.DeploymentName";
    private const string Namespace = "Squid.Action.KubernetesContainers.Namespace";
    private const string Workload = "squid-acme-web-p#{Squid.Project.Id}-e#{Squid.Environment.Id}";
    private const string NamespaceTemplate = "#{if Squid.Publish.Input.namespace}#{Squid.Publish.Input.namespace}#{/if}#{unless Squid.Publish.Input.namespace}#{Squid.Action.Kubernetes.Namespace}#{/unless}";

    // A Deployment or Service name: a DNS-1035 label (it starts with a letter), at most 63 characters.
    private static readonly Regex KubernetesName = new("^[a-z]([-a-z0-9]{0,61}[a-z0-9])?$");

    private static Task<DeploymentPlan> RenderAsync(params (string, string)[] facts) => RenderAsync("Acme.Web", facts);

    private static Task<DeploymentPlan> RenderAsync(string packageId, params (string, string)[] facts) => new KubernetesContainersRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(facts), packageId, "k8s", "web"), CancellationToken.None);

    [Fact]
    public void APackageWithADockerfile_Fits_BelowTheDockerfileRecipe()
    {
        var match = new KubernetesContainersRecipe().Match(RecipeFacts.Of(RecipeFacts.Dockerfile()));

        match.Score.ShouldBe(KubernetesContainersRecipe.FitsScore);
        match.Score.ShouldBeLessThan(DockerfileRecipe.FitsScore);
        match.Reasons.ShouldContain(r => r.Contains("build and push the image first"));
        new KubernetesContainersRecipe().Match(RecipeFacts.Of(RecipeFacts.Static())).Score.ShouldBe(0);
    }

    [Fact]
    public void WithoutARecipeNamed_PublishingStillChoosesTheDockerfileRecipe()
    {
        var registry = new DeployRecipeRegistry([new StaticSiteRecipe(), new DockerfileRecipe(), new KubernetesContainersRecipe()]);

        registry.Select(RecipeFacts.Of(RecipeFacts.Dockerfile(), RecipeFacts.Static())).Candidates.Select(c => c.Kind).ShouldBe(["dockerfile", "kubernetes-containers", "static-site"]);
        registry.Find("Kubernetes-Containers").ShouldBeOfType<KubernetesContainersRecipe>();
    }

    [Fact]
    public async Task WithAKnownPort_TheStepRunsTheEnvironmentsImageOnThatPort_BehindAService()
    {
        var plan = await RenderAsync(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"));
        var step = plan.Steps.ShouldHaveSingleItem();
        var action = step.Actions.ShouldHaveSingleItem();

        step.Name.ShouldBe("Deploy to Kubernetes");
        step.TargetRoles.ShouldBe(["k8s", "web"]);
        (action.Name, action.ActionType, action.Package).ShouldBe(("Deploy to Kubernetes", "Squid.KubernetesDeployContainers", null));
        action.Properties.ShouldBe(new Dictionary<string, string>
        {
            [DeploymentName] = Workload,
            [Namespace] = NamespaceTemplate,
            [Containers] = """[{"Name":"squid-acme-web","Image":"#{Squid.Publish.Input.image | JsonEscape}","Ports":[{"key":"http","value":"8080","option":"TCP"}]}]""",
            ["Squid.Action.KubernetesContainers.ServiceName"] = Workload,
            ["Squid.Action.KubernetesContainers.ServicePorts"] = """[{"name":"http","port":"8080","targetPort":"8080","protocol":"TCP"}]"""
        }, ignoreOrder: true);
    }

    [Fact]
    public async Task SquidYamlsPort_WinsOverTheDockerfilesExpose()
    {
        var plan = await RenderAsync(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"), (PackageFactKeys.SquidRunPort, "3000"));

        plan.Steps[0].Actions[0].Properties[Containers].ShouldContain("\"value\":\"3000\"");
    }

    [Fact]
    public async Task WithNoKnownPort_ThereIsNoPortAndNoService()
    {
        var plan = await RenderAsync(RecipeFacts.Dockerfile());

        plan.Steps[0].Actions[0].Properties.Keys.ShouldBe([DeploymentName, Namespace, Containers], ignoreOrder: true);
        plan.Steps[0].Actions[0].Properties[Containers].ShouldBe("""[{"Name":"squid-acme-web","Image":"#{Squid.Publish.Input.image | JsonEscape}"}]""");
    }

    [Fact]
    public async Task TheImageAndAnOptionalNamespace_AreTheInputs_ANewImageNeverChangesTheProcess()
    {
        var plan = await RenderAsync(RecipeFacts.Dockerfile());

        plan.Inputs.Select(i => (i.Name, i.Type, i.Secret, i.Optional)).ShouldBe([("image", PlanInputType.ContainerImage, false, false), ("namespace", PlanInputType.KubernetesNamespace, false, true)]);
        plan.Inputs[0].Description.ShouldContain("without credentials");
        plan.Inputs[0].Description.ShouldContain("publish to each environment with its image before deploying there");
        plan.Inputs[1].Description.ShouldContain("empty uses the target's own namespace");
        DeploymentPlanFingerprint.Of(plan).ShouldBe(DeploymentPlanFingerprint.Of(await RenderAsync(RecipeFacts.Dockerfile())));
    }

    // ── At deploy time ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("Acme.Web")]
    [InlineData("Acme.Very.Long.Package.Identifier.For.The.Shop.Web.Frontend.Service")]
    [InlineData("---")]
    public async Task TheWorkloadName_IsAKubernetesName_WithTheLargestIds(string packageId)
    {
        var name = Expand((await RenderAsync(packageId, RecipeFacts.Dockerfile())).Steps[0].Actions[0].Properties[DeploymentName], Variables(int.MaxValue, int.MaxValue));

        name.Length.ShouldBeLessThanOrEqualTo(KubernetesContainersRecipe.MaxNameLength);
        name.ShouldMatch(KubernetesName.ToString());
    }

    [Fact]
    public async Task TwoEnvironmentsOnOneCluster_GetTheirOwnDeploymentAndService()
    {
        var plan = await RenderAsync(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"));

        var staging = await GenerateAsync(plan, Variables(5, 11));
        var production = await GenerateAsync(plan, Variables(5, 12));

        staging["deployment.yaml"].ShouldContain("name: \"squid-acme-web-p5-e11\"");
        production["deployment.yaml"].ShouldContain("name: \"squid-acme-web-p5-e12\"");
        staging["service.yaml"].ShouldContain("name: \"squid-acme-web-p5-e11\"");
        production["service.yaml"].ShouldContain("name: \"squid-acme-web-p5-e12\"");
        production["deployment.yaml"].ShouldNotContain("-e11");
        staging["deployment.yaml"].ShouldContain("registry.example.com/acme/web:1.0.0");
    }

    [Theory]
    [InlineData(null, "team-a", "team-a")]
    [InlineData("", "team-a", "team-a")]
    [InlineData("apps", "team-a", "apps")]
    [InlineData(null, "", "default")]
    public async Task TheNamespace_IsTheEnvironmentsInput_ElseTheTargetsOwn(string input, string endpointNamespace, string expected)
    {
        var variables = Variables(5, 11, endpointNamespace);

        if (input != null) variables.Set(PlanInputVariables.Name(PlanInputNames.Namespace), input);

        var plan = await RenderAsync(RecipeFacts.Dockerfile());
        var action = VariableExpander.ExpandActionProperties(Dto(plan), variables);
        var intent = (KubernetesApplyIntent)await ((IActionHandler)new KubernetesYamlActionHandler([new KubernetesContainersActionYamlGenerator()])).DescribeIntentAsync(new ActionExecutionContext { Step = new DeploymentStepDto { Name = "k8s" }, Action = action, Variables = [] }, CancellationToken.None);

        intent.Namespace.ShouldBe(expected);
    }

    // What a deployment substitutes: the project and environment ids, the endpoint's namespace and the environment's image.
    private static VariableDictionary Variables(int projectId, int environmentId, string endpointNamespace = "")
    {
        var variables = new VariableDictionary();

        variables.Set("Squid.Project.Id", projectId.ToString());
        variables.Set("Squid.Environment.Id", environmentId.ToString());
        variables.Set("Squid.Action.Kubernetes.Namespace", endpointNamespace);
        variables.Set(PlanInputVariables.Name(PlanInputNames.Image), "registry.example.com/acme/web:1.0.0");

        return variables;
    }

    private static string Expand(string template, VariableDictionary variables) => VariableExpander.ExpandString(template, variables);

    private static DeploymentActionDto Dto(DeploymentPlan plan) => new() { Name = "k8s", ActionType = plan.Steps[0].Actions[0].ActionType, Properties = plan.Steps[0].Actions[0].Properties.Select(p => new DeploymentActionPropertyDto { PropertyName = p.Key, PropertyValue = p.Value }).ToList() };

    private static async Task<Dictionary<string, string>> GenerateAsync(DeploymentPlan plan, VariableDictionary variables)
    {
        var action = VariableExpander.ExpandActionProperties(Dto(plan), variables);
        var files = await new KubernetesContainersActionYamlGenerator().GenerateAsync(new DeploymentStepDto { Name = "k8s" }, action, CancellationToken.None);

        return files.ToDictionary(f => f.Key, f => Encoding.UTF8.GetString(f.Value));
    }
}
