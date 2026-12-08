using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="KubernetesDeploySecretActionHandler"/>; without a name and values the step applies nothing.</summary>
public sealed class KubernetesDeploySecretActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesDeploySecret,
        "Deploy Kubernetes Secret",
        "Create or update one Kubernetes Secret.",
        ActionPackageModel.None,
        [.. KubernetesContainersActionTypeDescriptor.Secret, .. Apply],
        new Dictionary<string, string> { [KubernetesProperties.SecretName] = "app-secrets", [KubernetesProperties.SecretValues] = "{\"API_TOKEN\":\"#{ApiToken}\"}" });

    public ActionTypeSpec Spec => Definition;
}
