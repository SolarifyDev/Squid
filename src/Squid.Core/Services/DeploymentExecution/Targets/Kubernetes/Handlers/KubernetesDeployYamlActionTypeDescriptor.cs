using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="KubernetesDeployYamlActionHandler"/>: inline YAML wins, else the feed package, else <c>./content/</c>.</summary>
public sealed class KubernetesDeployYamlActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesDeployRawYaml,
        "Deploy Kubernetes YAML",
        "Apply raw Kubernetes manifests, inline or from a feed package, with kubectl.",
        ActionPackageModel.Action,
        [
            YamlKey(KubernetesRawYamlProperties.InlineYaml, "Paste the manifests to apply. Set this or FeedId + PackageId; when set, the package is ignored.").WithSchema(KubernetesPropertySchemas.Manifests),
            PackageFeedId,
            PackageId,
            Syntax,
            .. Apply,
            WaitForJobs
        ],
        new Dictionary<string, string> { [KubernetesRawYamlProperties.InlineYaml] = "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: app-settings\ndata:\n  LOG_LEVEL: info\n" });

    public ActionTypeSpec Spec => Definition;
}
