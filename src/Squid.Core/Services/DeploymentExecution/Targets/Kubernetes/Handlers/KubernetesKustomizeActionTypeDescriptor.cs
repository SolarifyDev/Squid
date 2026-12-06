using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="KubernetesKustomizeActionHandler"/>: runs <c>kustomize build</c> on the target's filesystem, then applies.</summary>
public sealed class KubernetesKustomizeActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesKustomize,
        "Deploy with Kustomize",
        "Build a kustomize overlay on the target and apply the result with kubectl.",
        ActionPackageModel.None,
        [
            PathKey(KubernetesKustomizeProperties.OverlayPath, "Set the overlay to build: a kustomize remote URL, or a directory that already exists on the target.") with { Default = "." },
            PathKey(KubernetesKustomizeProperties.CustomKustomizePath, "Set the path of a kustomize binary to use instead of the one on PATH."),
            StringKey(KubernetesKustomizeProperties.AdditionalArgs, "Add extra arguments for kustomize build."),
            Namespace,
            ServerSideApply,
            FieldManager,
            ForceConflicts,
            Syntax
        ],
        new Dictionary<string, string> { [KubernetesKustomizeProperties.OverlayPath] = "https://github.com/kubernetes-sigs/kustomize//examples/helloWorld?ref=v5.4.3" }) with { Aliases = [SpecialVariables.ActionTypeAliases.KubernetesKustomize] };

    public ActionTypeSpec Spec => Definition;
}
