using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>
/// Spec of <see cref="KubernetesYamlActionHandler"/> and <see cref="KubernetesContainersActionYamlGenerator"/>: a workload plus optional
/// Service, ConfigMap, Secret, Ingress and custom resource. The resource groups are shared with the single-resource action types.
/// </summary>
public sealed class KubernetesContainersActionTypeDescriptor : IActionTypeDescriptor
{
    internal static readonly PropertySpec DeploymentName = StringKey(KubernetesProperties.DeploymentName, "Set the workload name: a lowercase DNS-1123 name; unset uses the action name as-is.");

    internal static readonly PropertySpec DeploymentLabels = JsonKey(KubernetesProperties.DeploymentLabels, "Set labels as a JSON object; they also form the selector (default app=<name>).").WithSchema(KubernetesPropertySchemas.StringMap);

    internal static readonly IReadOnlyList<PropertySpec> Service =
    [
        StringKey(KubernetesProperties.ServiceName, "Set the Service name; with ServicePorts it creates a Service.").Required(),
        JsonKey(KubernetesProperties.ServicePorts, "List ports as JSON: [{\"name\",\"port\",\"targetPort\",\"nodePort\",\"protocol\"}].").Required().WithSchema(KubernetesPropertySchemas.ServicePorts),
        StringKey(KubernetesProperties.ServiceType, "Set the Service type, for example ClusterIP, NodePort or LoadBalancer.") with { Default = KubernetesServiceTypeValues.ClusterIp },
        StringKey(KubernetesProperties.ServiceClusterIp, "Set a fixed cluster IP, or None for a headless Service."),
        JsonKey(KubernetesProperties.ServiceAnnotations, "Set Service annotations as a JSON object.").WithSchema(KubernetesPropertySchemas.StringMap)
    ];

    internal static readonly IReadOnlyList<PropertySpec> ConfigMap =
    [
        StringKey(KubernetesProperties.ConfigMapName, "Set the ConfigMap name; with values it creates a ConfigMap.").Required(),
        JsonKey(KubernetesProperties.ConfigMapValues, "Set the ConfigMap data as a JSON object of key to value.").Required().WithSchema(KubernetesPropertySchemas.StringMap)
    ];

    internal static readonly IReadOnlyList<PropertySpec> Secret =
    [
        StringKey(KubernetesProperties.SecretName, "Set the Secret name; with values it creates a Secret.").Required(),
        JsonKey(KubernetesProperties.SecretValues, "Set the Secret data as a JSON object (or [{Key,Value}]); reference sensitive variables.").Required().AsSecret().WithSchema(KubernetesPropertySchemas.StringMap)
    ];

    internal static readonly IReadOnlyList<PropertySpec> Ingress =
    [
        JsonKey(KubernetesProperties.IngressRules, "List Ingress rules as JSON: [{host, http:{paths:[{path, pathType, backend}]}}].").Required().WithSchema(KubernetesPropertySchemas.IngressRules),
        StringKey(KubernetesProperties.IngressName, "Set the Ingress name.") with { Default = KubernetesIngressDefaultValues.Name },
        StringKey(KubernetesProperties.IngressClassName, "Set the ingress class name."),
        JsonKey(KubernetesProperties.IngressAnnotations, "Set Ingress annotations as a JSON object.").WithSchema(KubernetesPropertySchemas.StringMap),
        JsonKey(KubernetesProperties.IngressTlsCertificates, "List TLS entries as JSON: [{secretName, hosts:[...]}].").WithSchema(KubernetesPropertySchemas.IngressTls)
    ];

    private static readonly IReadOnlyList<PropertySpec> Workload =
    [
        JsonKey(KubernetesProperties.Containers, "List the containers as JSON (Name, Image or FeedId+PackageId, Ports, Resources, env, probes); none means no workload.").WithSchema(KubernetesPropertySchemas.Containers),
        EnumKey(KubernetesProperties.DeploymentResourceType, "Choose the workload kind.", KubernetesResourceTypeValues.Deployment, Value(KubernetesResourceTypeValues.Deployment), Value(KubernetesResourceTypeValues.StatefulSet), Value(KubernetesResourceTypeValues.DaemonSet), Value(KubernetesResourceTypeValues.Job)),
        DeploymentName,
        IntKey(KubernetesProperties.Replicas, "Set the replica count.", "1"),
        EnumKey(KubernetesProperties.DeploymentStyle, "Choose how a Deployment rolls out; BlueGreen switches the Service between two slots.", KubernetesDeploymentStrategyValues.RollingUpdate, Value(KubernetesDeploymentStrategyValues.RollingUpdate), Value(KubernetesDeploymentStrategyValues.Recreate), Value(KubernetesDeploymentStrategyValues.BlueGreen)),
        EnumKey(KubernetesProperties.BlueGreenActiveSlot, "Set the slot that is live before the first blue/green deployment.", null, Value("blue"), Value("green")),
        StringKey(KubernetesProperties.MaxUnavailable, "Set the rolling update maxUnavailable (number or percent)."),
        StringKey(KubernetesProperties.MaxSurge, "Set the rolling update maxSurge (number or percent)."),
        IntKey(KubernetesProperties.RevisionHistoryLimit, "Set how many old ReplicaSets to keep."),
        IntKey(KubernetesProperties.ProgressDeadlineSeconds, "Set the rollout progress deadline in seconds."),
        DeploymentLabels,
        JsonKey(KubernetesProperties.DeploymentAnnotations, "Set workload annotations as a JSON object.").WithSchema(KubernetesPropertySchemas.StringMap),
        JsonKey(KubernetesProperties.PodAnnotations, "Set pod annotations as a JSON object.").WithSchema(KubernetesPropertySchemas.StringMap),
        JsonKey(KubernetesProperties.CombinedVolumes, "List volumes as JSON: [{Name, Type, ReferenceName, ResourceNameMode, Items}].").WithSchema(KubernetesPropertySchemas.Volumes)
    ];

    private static readonly IReadOnlyList<PropertySpec> Pod =
    [
        IntKey(KubernetesProperties.PodTerminationGracePeriodSeconds, "Set the pod termination grace period in seconds."),
        StringKey(KubernetesProperties.PodPriorityClassName, "Set the pod priority class name."),
        StringKey(KubernetesProperties.PodRestartPolicy, "Set the pod restart policy (Always, OnFailure or Never; a Job uses Never).") with { Default = KubernetesPodDefaultValues.RestartPolicyAlways },
        StringKey(KubernetesProperties.PodDnsPolicy, "Set the pod DNS policy.") with { Default = KubernetesPodDefaultValues.DnsPolicyClusterFirst },
        StringKey(KubernetesProperties.PodDnsNameservers, "List DNS nameservers, comma-separated."),
        StringKey(KubernetesProperties.PodDnsSearches, "List DNS search domains, comma-separated."),
        JsonKey(KubernetesProperties.DnsConfigOptions, "List DNS options as JSON: [{name, value}].").WithSchema(KubernetesPropertySchemas.DnsOptions),
        StringKey(KubernetesProperties.PodReadinessGates, "List readiness gate condition types, comma- or newline-separated."),
        StringKey(KubernetesProperties.ServiceAccountName, "Set the pod's service account."),
        BoolKey(KubernetesProperties.PodHostNetworking, "Set True to use the host network."),
        IntKey(KubernetesProperties.PodSecurityFsGroup, "Set the pod fsGroup."),
        IntKey(KubernetesProperties.PodSecurityRunAsUser, "Set the pod runAsUser."),
        IntKey(KubernetesProperties.PodSecurityRunAsGroup, "Set the pod runAsGroup."),
        BoolKey(KubernetesProperties.PodSecurityRunAsNonRoot, "Set True to require a non-root user."),
        StringKey(KubernetesProperties.PodSecuritySupplementalGroups, "List supplemental group ids, comma-separated."),
        StringKey(KubernetesProperties.PodSecuritySeLinuxLevel, "Set the SELinux level."),
        StringKey(KubernetesProperties.PodSecuritySeLinuxRole, "Set the SELinux role."),
        StringKey(KubernetesProperties.PodSecuritySeLinuxType, "Set the SELinux type."),
        StringKey(KubernetesProperties.PodSecuritySeLinuxUser, "Set the SELinux user."),
        JsonKey(KubernetesProperties.PodSecuritySysctls, "List sysctls as JSON: [{name, value}].").WithSchema(KubernetesPropertySchemas.Sysctls),
        JsonKey(KubernetesProperties.PodSecurityImagePullSecrets, "List image pull secrets as JSON: [{name}].").WithSchema(KubernetesPropertySchemas.ImagePullSecrets),
        JsonKey(KubernetesProperties.HostAliases, "List host aliases as JSON: [{ip, hostnames:[...]}].").WithSchema(KubernetesPropertySchemas.HostAliases),
        JsonKey(KubernetesProperties.Tolerations, "List tolerations as JSON: [{key, operator, value, effect}].").WithSchema(KubernetesPropertySchemas.Tolerations),
        JsonKey(KubernetesProperties.NodeAffinity, "Set node affinity as JSON.").WithSchema(KubernetesPropertySchemas.Affinity("NodeAffinity")),
        JsonKey(KubernetesProperties.PodAffinity, "Set pod affinity as JSON.").WithSchema(KubernetesPropertySchemas.Affinity("PodAffinity")),
        JsonKey(KubernetesProperties.PodAntiAffinity, "Set pod anti-affinity as JSON.").WithSchema(KubernetesPropertySchemas.Affinity("PodAntiAffinity"))
    ];

    // In the containers step the attached resources are optional: each is generated only when its own keys are set.
    private static IEnumerable<PropertySpec> Optional(IEnumerable<PropertySpec> specs) => specs.Select(s => s with { Required = PropertyRequirement.Never });

    // The containers step appends the deployment id to the ConfigMap and Secret it creates, and rewrites the step's own references to them.
    private static IEnumerable<PropertySpec> Suffixed(IEnumerable<PropertySpec> specs, string nameKey, string resource) => Optional(specs).Select(s => s.Key == nameKey ? s with { Help = $"Set the {resource} base name; the deployed name gets a -<deploymentId> suffix." } : s);

    public static readonly ActionTypeSpec Definition = Resource(
        SpecialVariables.ActionTypes.KubernetesDeployContainers,
        "Configure and apply Kubernetes resources",
        "Deploy containers as a Deployment, StatefulSet, DaemonSet or Job, with optional Service, ConfigMap, Secret and Ingress.",
        ActionPackageModel.PerContainer,
        [
            .. Workload,
            .. Pod,
            .. Optional(Service),
            .. Suffixed(ConfigMap, KubernetesProperties.ConfigMapName, "ConfigMap"),
            .. Suffixed(Secret, KubernetesProperties.SecretName, "Secret"),
            .. Optional(Ingress),
            YamlKey(SpecialVariables.Action.KubernetesYaml, "Paste extra resource YAML to apply verbatim.").WithSchema(KubernetesPropertySchemas.Manifests),
            .. Apply,
            WaitForJobs
        ],
        new Dictionary<string, string> { [KubernetesProperties.Containers] = "[{\"Name\":\"web\",\"Image\":\"nginx:1.27\",\"Ports\":[{\"key\":\"http\",\"value\":\"80\",\"option\":\"TCP\"}]}]", [KubernetesProperties.DeploymentName] = "web", [KubernetesProperties.Replicas] = "2" });

    public ActionTypeSpec Spec => Definition;
}
