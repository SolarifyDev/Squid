using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>Spec of <see cref="HelmUpgradeActionHandler"/>: a chart from a Helm feed (FeedId + PackageId) or a local chart path.</summary>
public sealed class HelmUpgradeActionTypeDescriptor : IActionTypeDescriptor
{
    /// <summary>Derived from the model the handler deserializes ValueSources into, so the two cannot drift; an unknown Type is an issue, not a silent skip.</summary>
    internal static readonly PropertySchema ValueSourcesSchema = PropertySchemas.ArrayOf(PropertySchemas.FromModel(typeof(HelmUpgradeActionHandler.HelmValueSource), HelmUpgradeActionHandler.ValueSourceJson).Require(nameof(HelmUpgradeActionHandler.HelmValueSource.Type), nameof(HelmUpgradeActionHandler.HelmValueSource.Value)));

    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.HelmChartUpgrade,
        "Deploy a Helm Chart",
        "Install or upgrade a Helm release from a Helm feed chart or a local chart path.",
        ActionPackageModel.HelmChart,
        [
            StringKey(KubernetesHelmProperties.ReleaseName, "Set the Helm release name; unset uses the action name."),
            IntKey(KubernetesHelmProperties.ChartFeedId, "Set the id of the Helm feed that holds the chart."),
            StringKey(KubernetesHelmProperties.ChartPackageId, "Set the chart name in the Helm feed; the release picks its version."),
            PathKey(KubernetesHelmProperties.ChartPath, "Set a chart reference (e.g. oci://...) or a path that already exists on the target; used when no feed is set.") with { Default = "." },
            JsonKey(KubernetesHelmProperties.ValueSources, "List value sources as JSON: [{Type: InlineYaml|KeyValues, Value}]; for per-environment values, scope a variable and use it as the Value.").WithSchema(ValueSourcesSchema),
            YamlKey(KubernetesHelmProperties.YamlValues, "Paste a values.yaml; ignored when ValueSources is set.").WithSchema(PropertySchemas.AnyObject("Helm values: a YAML mapping.")),
            StringKey(KubernetesHelmProperties.KeyValues, "Set --set overrides as a JSON object of strings, or k1=v1,k2=v2."),
            BoolKey(KubernetesHelmProperties.ResetValues, "Set False to keep the values of the previous release (--reset-values off).", True),
            BoolKey(KubernetesHelmProperties.HelmWait, "Set True to wait until the release's resources are ready (--wait)."),
            BoolKey(KubernetesHelmProperties.WaitForJobs, "Set True to also wait for the release's Jobs (--wait-for-jobs)."),
            StringKey(KubernetesHelmProperties.Timeout, "Set the Helm timeout, for example 5m0s."),
            StringKey(KubernetesHelmProperties.AdditionalArgs, "Add extra arguments for helm upgrade."),
            PathKey(KubernetesHelmProperties.CustomHelmExecutable, "Set the path of a helm binary to use instead of the one on PATH."),
            StringKey(KubernetesHelmProperties.ClientVersion, "Do not set; a legacy key whose presence turns Wait on when Wait is unset.") with { Deprecated = true },
            Namespace,
            Syntax
        ],
        new Dictionary<string, string> { [KubernetesHelmProperties.ReleaseName] = "my-app", [KubernetesHelmProperties.ChartFeedId] = "1", [KubernetesHelmProperties.ChartPackageId] = "my-app" });

    public ActionTypeSpec Spec => Definition;
}
