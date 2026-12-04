using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="KubernetesDeployIngressActionHandler"/>; without rules the step applies nothing.</summary>
public sealed class KubernetesDeployIngressActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesDeployIngress,
        "Deploy Kubernetes Ingress",
        "Create or update one Kubernetes Ingress.",
        ActionPackageModel.None,
        [.. KubernetesContainersActionTypeDescriptor.Ingress, .. Apply],
        new Dictionary<string, string> { [KubernetesProperties.IngressName] = "my-app", [KubernetesProperties.IngressRules] = "[{\"host\":\"app.example.com\",\"http\":{\"paths\":[{\"path\":\"/\",\"pathType\":\"Prefix\",\"backend\":{\"service\":{\"name\":\"my-app\",\"port\":{\"number\":80}}}}]}}]" });

    public ActionTypeSpec Spec => Definition;
}
