using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="KubernetesDeployConfigMapActionHandler"/>; without a name and values the step applies nothing.</summary>
public sealed class KubernetesDeployConfigMapActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesDeployConfigMap,
        "Deploy Kubernetes ConfigMap",
        "Create or update one Kubernetes ConfigMap.",
        ActionPackageModel.None,
        [.. KubernetesContainersActionTypeDescriptor.ConfigMap, .. Apply],
        new Dictionary<string, string> { [KubernetesProperties.ConfigMapName] = "app-settings", [KubernetesProperties.ConfigMapValues] = "{\"LOG_LEVEL\":\"info\"}" });

    public ActionTypeSpec Spec => Definition;
}
