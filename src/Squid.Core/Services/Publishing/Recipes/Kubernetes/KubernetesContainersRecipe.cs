using System.Globalization;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Kubernetes;

/// <summary>
/// Runs the image built from the package's Dockerfile as a Kubernetes Deployment, with a ClusterIP Service when the port the app listens on is known
/// (<c>run.port</c> in <c>squid.yaml</c> or the Dockerfile's <c>EXPOSE</c>). Squid does not build images and the built-in feed stores archives (it has no registry
/// API a cluster could pull from), so the image is an input: the reference the person or agent built from this package's Dockerfile and pushed to a registry
/// the cluster can pull from. The input is kept per environment like every recipe input, and the step reads it at deploy time, so a new image never changes the process.
/// The workload is named after the package and the deploy-time project and environment ids, so two environments sharing a cluster and namespace never share one; it
/// goes to the environment's <c>namespace</c> input, or, when that is empty, to the target's own namespace.
/// </summary>
public sealed class KubernetesContainersRecipe : IDeployRecipe
{
    public const string RecipeKind = "kubernetes-containers";

    /// <summary>Below the Dockerfile recipe's score, so a publish that names no recipe picks what it picked before this recipe existed.</summary>
    public const int FitsScore = 60;

    public const string StepName = "Deploy to Kubernetes";

    /// <summary>The longest name Kubernetes takes for a Deployment or a Service (a DNS label).</summary>
    public const int MaxNameLength = 63;

    private const string PortName = "http";
    private const string Protocol = "TCP";

    public string Kind => RecipeKind;

    public RecipeDeclaration Declaration { get; } = new()
    {
        ActionTypes = [SpecialVariables.ActionTypes.KubernetesDeployContainers],
        TargetKinds = [ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent],
        Inputs = [ImageInput(), NamespaceInput()]
    };

    /// <summary>The Deployment and Service name: the package's readable base, then the project and environment ids the deployment substitutes.</summary>
    public static string WorkloadName(string packageId) => $"{ContainerAppPlan.ContainerNameBase(packageId)}-p#{{{SpecialVariables.Project.Id}}}-e#{{{SpecialVariables.Environment.Id}}}";

    /// <summary>The environment's namespace input when it has a value, else the namespace the target's endpoint names (the deployment's default when it names none).</summary>
    public static string NamespaceTemplate()
    {
        var input = PlanInputVariables.Name(PlanInputNames.Namespace);

        return $"#{{if {input}}}#{{{input}}}#{{/if}}#{{unless {input}}}#{{{SpecialVariables.Kubernetes.Namespace}}}#{{/unless}}";
    }

    public RecipeMatch Match(PackageFacts facts)
    {
        if (!facts.Is(PackageFactKeys.MarkerDockerfile)) return new RecipeMatch { Reasons = ["The package has no Dockerfile"] };

        return new RecipeMatch { Score = FitsScore, Reasons = ["The package has a Dockerfile", "Runs the image built from it on Kubernetes: build and push the image first, then give its reference as the image input"] };
    }

    public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct)
    {
        var port = ContainerAppPlan.DeclaredPort(context.Facts);
        var action = new PlanAction { Name = StepName, ActionType = SpecialVariables.ActionTypes.KubernetesDeployContainers, Properties = Properties(context.PackageId, port) };

        return Task.FromResult(new DeploymentPlan { Inputs = [ImageInput(), NamespaceInput()], Steps = [new PlanStep { Name = StepName, TargetRoles = context.TargetRoles.ToList(), Actions = [action] }] });
    }

    private static PlanInput ImageInput() => new() { Name = PlanInputNames.Image, Description = "The image built from the package's Dockerfile and pushed to a registry the cluster can pull from without credentials (image pull secrets are not set up yet), as registry/name:tag or registry/name@sha256:digest; Squid does not build or store images. It is kept for this environment only: publish to each environment with its image before deploying there.", Type = PlanInputType.ContainerImage };

    private static PlanInput NamespaceInput() => new() { Name = PlanInputNames.Namespace, Description = "Optional: the Kubernetes namespace to deploy into in this environment; empty uses the target's own namespace (the one its endpoint names, else default).", Type = PlanInputType.KubernetesNamespace, Optional = true };

    private static Dictionary<string, string> Properties(string packageId, int? port)
    {
        var workload = WorkloadName(packageId);
        var properties = new Dictionary<string, string> { [KubernetesProperties.DeploymentName] = workload, [KubernetesProperties.Namespace] = NamespaceTemplate(), [KubernetesProperties.Containers] = ContainersJson(ContainerAppPlan.ContainerNameBase(packageId), port) };

        if (port == null) return properties;

        properties[KubernetesProperties.ServiceName] = workload;
        properties[KubernetesProperties.ServicePorts] = ServicePortsJson(port.Value);

        return properties;
    }

    // The image is the environment's input, substituted when the step runs: checked to be a plain reference when it is given, and JSON-escaped when substituted.
    private static string ContainersJson(string name, int? port)
    {
        var container = new Dictionary<string, object> { [KubernetesContainerPayloadProperties.Name] = name, [KubernetesContainerPayloadProperties.Image] = $"#{{{PlanInputVariables.Name(PlanInputNames.Image)} | JsonEscape}}" };

        if (port != null) container[KubernetesContainerPayloadProperties.Ports] = new[] { ContainerPort(port.Value) };

        return JsonSerializer.Serialize(new[] { container });
    }

    private static Dictionary<string, string> ContainerPort(int port) => new() { [KubernetesContainerPortPayloadProperties.Name] = PortName, [KubernetesContainerPortPayloadProperties.ContainerPort] = Number(port), [KubernetesContainerPortPayloadProperties.Protocol] = Protocol };

    private static string ServicePortsJson(int port)
    {
        var servicePort = new Dictionary<string, string> { [KubernetesServicePortPayloadProperties.Name] = PortName, [KubernetesServicePortPayloadProperties.Port] = Number(port), [KubernetesServicePortPayloadProperties.TargetPort] = Number(port), [KubernetesServicePortPayloadProperties.Protocol] = Protocol };

        return JsonSerializer.Serialize(new[] { servicePort });
    }

    private static string Number(int port) => port.ToString(CultureInfo.InvariantCulture);
}
