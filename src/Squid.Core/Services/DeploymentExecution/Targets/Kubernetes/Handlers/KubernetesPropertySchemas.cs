using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.PropertySchemas;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>
/// The shapes <see cref="KubernetesPropertyParser"/>, the resource generators and <see cref="PodTemplateYamlBuilder"/> read, declared by hand
/// because they parse ad hoc (<c>TryGetProperty</c>, case-sensitive) rather than into a model. Every key is the parser's own payload constant.
/// Where the parser calls <c>GetString</c> the type is string: a number there throws, and the whole value (every container) is dropped.
/// </summary>
internal static class KubernetesPropertySchemas
{
    // ── Shared ──────────────────────────────────────────────────────────────

    private static readonly PropertySchema KeyValueItem = Obj((KubernetesKeyValuePayloadProperties.PascalKey, Str()), (KubernetesKeyValuePayloadProperties.PascalValue, Str()), (KubernetesKeyValuePayloadProperties.LowerKey, Str()), (KubernetesKeyValuePayloadProperties.LowerValue, Str()));

    /// <summary><c>ParseStringDictionaryProperty</c>: an object of string values, or a list of {Key, Value} (or {key, value}) entries.</summary>
    internal static readonly PropertySchema StringMap = Any("An object of string values, or a list of {Key, Value}.", MapOf(Str()), ArrayOf(KeyValueItem));

    private static readonly PropertySchema TrueFalse = Str("True or False.");

    // A list of strings, or one string split into lines.
    private static readonly PropertySchema Lines = Any(null, ArrayOf(Str()), Str("One entry per line."));

    // ── Containers ──────────────────────────────────────────────────────────

    private static readonly PropertySchema ContainerPort = Obj((KubernetesContainerPortPayloadProperties.Name, Str("The port name; default http.")), (KubernetesContainerPortPayloadProperties.ContainerPort, Str("The container port number, as a string.")), (KubernetesContainerPortPayloadProperties.Protocol, Str("TCP (default), UDP or SCTP.")));

    private static readonly PropertySchema Resources = Obj((KubernetesContainerResourcePayloadProperties.Requests, MapOf(Str(), "cpu, memory, …: string quantities such as \"250m\" or \"256Mi\".")), (KubernetesContainerResourcePayloadProperties.Limits, MapOf(Str(), "cpu, memory, …: string quantities.")));

    private static readonly PropertySchema VolumeMount = Obj((KubernetesContainerVolumeMountPayloadProperties.VolumeName, Str("The volume name.")), (KubernetesContainerVolumeMountPayloadProperties.MountPath, Str("The mount path.")), (KubernetesContainerVolumeMountPayloadProperties.SubPath, Str("The sub path."))).Require(KubernetesContainerVolumeMountPayloadProperties.VolumeName, KubernetesContainerVolumeMountPayloadProperties.MountPath);

    private static readonly PropertySchema EnvVar = Obj((KubernetesContainerEnvVarPayloadProperties.Key, Str("The variable name.")), (KubernetesContainerEnvVarPayloadProperties.Value, Str("The value."))).Require(KubernetesContainerEnvVarPayloadProperties.Key);

    private static readonly PropertySchema EnvVarSource = Obj((KubernetesContainerEnvVarSourcePayloadProperties.Key, Str("The variable name.")), (KubernetesContainerEnvVarSourcePayloadProperties.Value, Str("The ConfigMap or Secret name.")), (KubernetesContainerEnvVarSourcePayloadProperties.Option, Str("The key in it.")), (KubernetesContainerEnvVarSourcePayloadProperties.Optional, TrueFalse)).Require(KubernetesContainerEnvVarSourcePayloadProperties.Key).Named("EnvVarSource");

    private static readonly PropertySchema FieldRef = Obj((KubernetesContainerFieldRefPayloadProperties.Key, Str("The variable name.")), (KubernetesContainerFieldRefPayloadProperties.Value, Str("The field path, e.g. metadata.name."))).Require(KubernetesContainerFieldRefPayloadProperties.Key);

    private static readonly PropertySchema ConfigMapEnvFrom = Obj((KubernetesContainerEnvFromPayloadProperties.Name, Str("The ConfigMap name.")), (KubernetesContainerEnvFromPayloadProperties.Prefix, Str("A variable name prefix.")), (KubernetesContainerEnvFromPayloadProperties.Optional, TrueFalse)).Require(KubernetesContainerEnvFromPayloadProperties.Name);

    private static readonly PropertySchema SecretEnvFrom = Obj((KubernetesContainerSecretEnvFromPayloadProperties.Name, Str("The Secret name.")), (KubernetesContainerSecretEnvFromPayloadProperties.Prefix, Str("A variable name prefix.")), (KubernetesContainerSecretEnvFromPayloadProperties.Optional, TrueFalse)).Require(KubernetesContainerSecretEnvFromPayloadProperties.Name);

    private static readonly PropertySchema Exec = Obj((KubernetesProbeActionPayloadProperties.Command, Lines)).Named("ExecAction");

    private static readonly PropertySchema HttpHeader = Obj((KubernetesProbeActionPayloadProperties.Name, Str()), (KubernetesProbeActionPayloadProperties.Value, Str()));

    private static readonly (string, PropertySchema)[] HttpGetFields = [(KubernetesProbeActionPayloadProperties.Host, Str()), (KubernetesProbeActionPayloadProperties.Path, Str()), (KubernetesProbeActionPayloadProperties.Port, Str("The port number or name, as a string.")), (KubernetesProbeActionPayloadProperties.Scheme, Str("HTTP or HTTPS.")), (KubernetesProbeActionPayloadProperties.HttpHeaders, ArrayOf(HttpHeader))];

    private static readonly (string, PropertySchema)[] TcpSocketFields = [(KubernetesProbeActionPayloadProperties.Host, Str()), (KubernetesProbeActionPayloadProperties.Port, Str("The port number or name, as a string."))];

    private static readonly PropertySchema HttpGet = Obj(HttpGetFields).Named("HttpGetAction");

    private static readonly PropertySchema TcpSocket = Obj(TcpSocketFields).Named("TcpSocketAction");

    private static readonly PropertySchema Probe = Obj(
        (KubernetesContainerProbePayloadProperties.Type, Str("exec, httpGet or tcpSocket; informational.")),
        (KubernetesContainerProbePayloadProperties.Exec, Exec),
        (KubernetesContainerProbePayloadProperties.HttpGet, HttpGet),
        (KubernetesContainerProbePayloadProperties.TcpSocket, TcpSocket),
        (KubernetesContainerProbePayloadProperties.InitialDelaySeconds, Str("Seconds, as a string.")),
        (KubernetesContainerProbePayloadProperties.PeriodSeconds, Str("Seconds, as a string.")),
        (KubernetesContainerProbePayloadProperties.TimeoutSeconds, Str("Seconds, as a string.")),
        (KubernetesContainerProbePayloadProperties.SuccessThreshold, Str("A count, as a string.")),
        (KubernetesContainerProbePayloadProperties.FailureThreshold, Str("A count, as a string."))).Named("Probe");

    private static readonly PropertySchema HookType = OneOf(null, KubernetesContainerProbePayloadProperties.Exec, KubernetesContainerProbePayloadProperties.HttpGet, KubernetesContainerProbePayloadProperties.TcpSocket).IgnoringCase();

    // ParseLifecycleHandler reads a hook in one of two forms: flat, its fields next to a type (exec: command; httpGet: host, path, port, scheme,
    // httpHeaders; tcpSocket: host, port); or nested, under exec / httpGet / tcpSocket, with or without a type (the editor saves this form).
    private static readonly PropertySchema FlatHook = Obj([(KubernetesContainerLifecyclePayloadProperties.Type, HookType), (KubernetesContainerLifecyclePayloadProperties.Command, Lines), .. HttpGetFields]).Require(KubernetesContainerLifecyclePayloadProperties.Type);

    private static readonly PropertySchema NestedHook = Obj(
        (KubernetesContainerLifecyclePayloadProperties.Type, HookType),
        (KubernetesContainerProbePayloadProperties.Exec, Exec),
        (KubernetesContainerProbePayloadProperties.HttpGet, HttpGet),
        (KubernetesContainerProbePayloadProperties.TcpSocket, TcpSocket));

    private static readonly PropertySchema LifecycleHandler = Any("{type, command} / {type, host, path, port, …} (flat), or {type?, exec|httpGet|tcpSocket: {…}} (nested).", NestedHook, FlatHook).Named("LifecycleHook");

    private static readonly PropertySchema Lifecycle = Obj((KubernetesContainerLifecyclePayloadProperties.PostStart, LifecycleHandler), (KubernetesContainerLifecyclePayloadProperties.PreStop, LifecycleHandler)).IgnoringCase();

    private static readonly PropertySchema SecurityContext = Obj(
        (KubernetesContainerSecurityContextPayloadProperties.RunAsUser, Str("A user id, as a string.")),
        (KubernetesContainerSecurityContextPayloadProperties.RunAsGroup, Str("A group id, as a string.")),
        (KubernetesContainerSecurityContextPayloadProperties.RunAsNonRoot, TrueFalse),
        (KubernetesContainerSecurityContextPayloadProperties.ReadOnlyRootFilesystem, TrueFalse),
        (KubernetesContainerSecurityContextPayloadProperties.AllowPrivilegeEscalation, TrueFalse),
        (KubernetesContainerSecurityContextPayloadProperties.Privileged, TrueFalse),
        (KubernetesSecurityContextPayloadProperties.Capabilities, Obj((KubernetesSecurityContextPayloadProperties.Add, ArrayOf(Str())), (KubernetesSecurityContextPayloadProperties.Drop, ArrayOf(Str())))),
        (KubernetesSecurityContextPayloadProperties.SeLinuxOptions, Obj((KubernetesSecurityContextPayloadProperties.Level, Str()), (KubernetesSecurityContextPayloadProperties.Role, Str()), (KubernetesSecurityContextPayloadProperties.Type, Str()), (KubernetesSecurityContextPayloadProperties.User, Str()))));

    private static readonly PropertySchema Container = Obj(
            (KubernetesContainerPayloadProperties.Name, Str("The container name; default container. Also the package reference name a release selects its version under.")),
            (KubernetesContainerPayloadProperties.Image, Str("A full image reference, e.g. nginx:1.27.")),
            (KubernetesContainerPayloadProperties.PackageId, Str("The image name in the feed; the release picks its tag.")),
            (KubernetesContainerPayloadProperties.FeedId, StrOrInt("The id of the container registry feed holding PackageId.")),
            (KubernetesContainerPayloadProperties.CreateFeedSecrets, TrueFalse.Describe("True to create an image pull secret from the feed's credentials.")),
            (KubernetesContainerPayloadProperties.IsInitContainer, TrueFalse.Describe("True for an init container.")),
            (KubernetesContainerPayloadProperties.Ports, ArrayOf(ContainerPort)),
            (KubernetesContainerPayloadProperties.Resources, Resources),
            (KubernetesContainerPayloadProperties.VolumeMounts, ArrayOf(VolumeMount)),
            (KubernetesContainerPayloadProperties.EnvironmentVariables, ArrayOf(EnvVar)),
            (KubernetesContainerPayloadProperties.ConfigMapEnvironmentVariables, ArrayOf(EnvVarSource)),
            (KubernetesContainerPayloadProperties.SecretEnvironmentVariables, ArrayOf(EnvVarSource)),
            (KubernetesContainerPayloadProperties.FieldRefEnvironmentVariables, ArrayOf(FieldRef)),
            (KubernetesContainerPayloadProperties.ConfigMapEnvFromSource, ArrayOf(ConfigMapEnvFrom)),
            (KubernetesContainerPayloadProperties.SecretEnvFromSource, ArrayOf(SecretEnvFrom)),
            (KubernetesContainerPayloadProperties.LivenessProbe, Probe),
            (KubernetesContainerPayloadProperties.ReadinessProbe, Probe),
            (KubernetesContainerPayloadProperties.StartupProbe, Probe),
            (KubernetesContainerPayloadProperties.SecurityContext, SecurityContext),
            (KubernetesContainerPayloadProperties.Lifecycle, Lifecycle),
            (KubernetesContainerPayloadProperties.ImagePullPolicy, Str("Always, IfNotPresent or Never.")),
            (KubernetesContainerPayloadProperties.TerminationMessagePath, Str()),
            (KubernetesContainerPayloadProperties.TerminationMessagePolicy, Str("File or FallbackToLogsOnError.")),
            (KubernetesContainerPayloadProperties.Command, Lines),
            (KubernetesContainerPayloadProperties.Args, Lines))
        with { AnyOf = [ImageGiven(KubernetesContainerPayloadProperties.Image), ImageGiven(KubernetesContainerPayloadProperties.PackageId)] };

    // GetFirstImagePropertyFromContainer takes the first of Image and PackageId that is not blank; with neither, every container is dropped.
    private static PropertySchema ImageGiven(string key) => Obj((key, Str().NonEmpty())).Opened().Require(key);

    internal static readonly PropertySchema Containers = ArrayOf(Container, "One entry per container; each needs Image, or PackageId (+ FeedId) whose version the release picks.");

    // ── Volumes ─────────────────────────────────────────────────────────────

    private static readonly PropertySchema VolumeItem = Obj((KubernetesVolumeItemPayloadProperties.Key, Str()), (KubernetesVolumeItemPayloadProperties.Path, Str()));

    internal static readonly PropertySchema Volumes = ArrayOf(Obj(
            (KubernetesVolumePayloadProperties.Name, Str("The volume name containers mount.")),
            (KubernetesVolumePayloadProperties.Type, OneOf(null, KubernetesVolumeTypeValues.ConfigMap, KubernetesVolumeTypeValues.Secret, KubernetesVolumeTypeValues.EmptyDir, KubernetesVolumeTypeValues.PersistentVolumeClaim, KubernetesVolumeTypeValues.HostPath).IgnoringCase()),
            (KubernetesVolumePayloadProperties.ReferenceName, Str("The ConfigMap, Secret or claim name, or the host path.")),
            (KubernetesVolumePayloadProperties.ResourceNameMode, OneOf("LinkedResource with no ReferenceName uses this step's own ConfigMap or Secret.", KubernetesVolumeResourceNameModes.LinkedResource, KubernetesVolumeResourceNameModes.CustomResource).IgnoringCase()),
            (KubernetesVolumePayloadProperties.Items, ArrayOf(VolumeItem)))
        .Require(KubernetesVolumePayloadProperties.Name, KubernetesVolumePayloadProperties.Type));

    // ── Service ─────────────────────────────────────────────────────────────

    internal static readonly PropertySchema ServicePorts = ArrayOf(Obj(
            (KubernetesServicePortPayloadProperties.Name, Str("The port name; default http.")),
            (KubernetesServicePortPayloadProperties.Port, StrOrInt("The Service port.")),
            (KubernetesServicePortPayloadProperties.TargetPort, StrOrInt("The container port number or name.")),
            (KubernetesServicePortPayloadProperties.NodePort, StrOrInt("The node port, for NodePort and LoadBalancer.")),
            (KubernetesServicePortPayloadProperties.Protocol, Str("TCP (default), UDP or SCTP.")))
        .Require(KubernetesServicePortPayloadProperties.Port));

    // ── Ingress ─────────────────────────────────────────────────────────────

    private static readonly PropertySchema ServicePortRef = Obj((KubernetesIngressPayloadProperties.Number, Int()));

    private static readonly PropertySchema Backend = Obj(
        (KubernetesIngressPayloadProperties.ServiceName, Str()),
        (KubernetesIngressPayloadProperties.ServicePort, StrOrInt("A port number or name.")),
        (KubernetesIngressPayloadProperties.Service, Obj((KubernetesIngressPayloadProperties.Name, Str()), (KubernetesIngressPayloadProperties.Port, ServicePortRef))));

    private static readonly PropertySchema IngressPath = Obj(
        (KubernetesIngressPayloadProperties.Path, Str("Default /.")),
        (KubernetesIngressPayloadProperties.PathType, Str("Prefix (default), Exact or ImplementationSpecific.")),
        (KubernetesIngressPayloadProperties.Backend, Backend.Describe("{serviceName, servicePort} or {service: {name, port: {number}}}.")),
        (KubernetesIngressPayloadProperties.ServiceName, Str("Flat form of backend.serviceName.")),
        (KubernetesIngressPayloadProperties.ServicePort, StrOrInt("Flat form of backend.servicePort.")));

    internal static readonly PropertySchema IngressRules = ArrayOf(Obj(
        (KubernetesIngressPayloadProperties.Host, Str()),
        (KubernetesIngressPayloadProperties.Http, Obj((KubernetesIngressPayloadProperties.Paths, ArrayOf(IngressPath)))),
        (KubernetesIngressPayloadProperties.Paths, ArrayOf(IngressPath).Describe("Flat form of http.paths."))));

    internal static readonly PropertySchema IngressTls = ArrayOf(Obj((KubernetesIngressPayloadProperties.SecretName, Str()), (KubernetesIngressPayloadProperties.Hosts, ArrayOf(Str()))));

    // ── Pod (passed through to the pod spec as Kubernetes reads it) ─────────

    internal static readonly PropertySchema DnsOptions = ArrayOf(Obj((KubernetesDnsOptionPayloadProperties.Name, Str()), (KubernetesDnsOptionPayloadProperties.Value, Str())).Require(KubernetesDnsOptionPayloadProperties.Name));

    internal static readonly PropertySchema Sysctls = ArrayOf(Obj((KubernetesSysctlPayloadProperties.Name, Str()), (KubernetesSysctlPayloadProperties.Value, Str())).Require(KubernetesSysctlPayloadProperties.Name, KubernetesSysctlPayloadProperties.Value));

    internal static readonly PropertySchema ImagePullSecrets = ArrayOf(Obj((KubernetesImagePullSecretPayloadProperties.Name, Str())).Require(KubernetesImagePullSecretPayloadProperties.Name));

    internal static readonly PropertySchema HostAliases = ArrayOf(Obj((KubernetesHostAliasPayloadProperties.Ip, Str()), (KubernetesHostAliasPayloadProperties.Hostnames, Any(null, ArrayOf(Str()), Str("Space-separated.")))).Require(KubernetesHostAliasPayloadProperties.Ip));

    internal static readonly PropertySchema Tolerations = ArrayOf(Obj(
        (KubernetesTolerationPayloadProperties.Key, Str()),
        (KubernetesTolerationPayloadProperties.Operator, Str("Equal or Exists.")),
        (KubernetesTolerationPayloadProperties.Value, Str()),
        (KubernetesTolerationPayloadProperties.Effect, Str("NoSchedule, PreferNoSchedule or NoExecute.")),
        (KubernetesTolerationPayloadProperties.TolerationSeconds, Int())));

    internal static PropertySchema Affinity(string kind) => AnyObject($"A Kubernetes {kind} object, as in a pod spec.");

    // ── YAML ────────────────────────────────────────────────────────────────

    internal static readonly PropertySchema Manifests = AnyObject("Kubernetes manifests: YAML documents separated by ---, each a mapping with apiVersion, kind and metadata.");
}
