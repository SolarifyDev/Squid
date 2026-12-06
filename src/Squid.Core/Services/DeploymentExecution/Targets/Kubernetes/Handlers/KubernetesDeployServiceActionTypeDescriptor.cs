using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="KubernetesDeployServiceActionHandler"/>; without a name and ports the step applies nothing.</summary>
public sealed class KubernetesDeployServiceActionTypeDescriptor : IActionTypeDescriptor
{
    private static readonly PropertySpec SelectedWorkload = StringKey(KubernetesProperties.DeploymentName, "Name the workload to select (app=<name>); unset selects app=<ServiceName>.");

    private static readonly PropertySpec SelectorLabels = JsonKey(KubernetesProperties.DeploymentLabels, "Set the selector labels as a JSON object; they replace the app=<name> selector.").WithSchema(KubernetesPropertySchemas.StringMap);

    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesDeployService,
        "Deploy Kubernetes Service",
        "Create or update one Kubernetes Service.",
        ActionPackageModel.None,
        [.. KubernetesContainersActionTypeDescriptor.Service, SelectedWorkload, SelectorLabels, .. Apply],
        new Dictionary<string, string> { [KubernetesProperties.ServiceName] = "my-app", [KubernetesProperties.ServicePorts] = "[{\"name\":\"http\",\"port\":\"80\",\"targetPort\":\"8080\"}]" });

    public ActionTypeSpec Spec => Definition;
}
