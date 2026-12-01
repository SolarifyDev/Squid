using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Message.Constants;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.OctopusImport;

namespace Squid.Core.Services.OctopusImport.Mapping.Actions;

public sealed class OctopusKubernetesDeployContainersActionMapper : IOctopusImportActionMapper
{
    private static readonly Dictionary<string, string> PropertyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Octopus.Action.KubernetesContainers.DeploymentResourceType"] = KubernetesProperties.DeploymentResourceType,
        ["Octopus.Action.KubernetesContainers.DeploymentName"] = KubernetesProperties.DeploymentName,
        ["Octopus.Action.KubernetesContainers.Namespace"] = KubernetesProperties.Namespace,
        ["Octopus.Action.KubernetesContainers.Replicas"] = KubernetesProperties.Replicas,
        ["Octopus.Action.KubernetesContainers.RevisionHistoryLimit"] = KubernetesProperties.RevisionHistoryLimit,
        ["Octopus.Action.KubernetesContainers.ProgressDeadlineSeconds"] = KubernetesProperties.ProgressDeadlineSeconds,
        ["Octopus.Action.KubernetesContainers.PodTerminationGracePeriodSeconds"] = KubernetesProperties.PodTerminationGracePeriodSeconds,
        ["Octopus.Action.KubernetesContainers.PodPriorityClassName"] = KubernetesProperties.PodPriorityClassName,
        ["Octopus.Action.KubernetesContainers.PodRestartPolicy"] = KubernetesProperties.PodRestartPolicy,
        ["Octopus.Action.KubernetesContainers.PodDnsPolicy"] = KubernetesProperties.PodDnsPolicy,
        ["Octopus.Action.KubernetesContainers.PodDnsNameservers"] = KubernetesProperties.PodDnsNameservers,
        ["Octopus.Action.KubernetesContainers.PodDnsSearches"] = KubernetesProperties.PodDnsSearches,
        ["Octopus.Action.KubernetesContainers.PodReadinessGates"] = KubernetesProperties.PodReadinessGates,
        ["Octopus.Action.KubernetesContainers.ServiceAccountName"] = KubernetesProperties.ServiceAccountName,
        ["Octopus.Action.KubernetesContainers.PodHostNetworking"] = KubernetesProperties.PodHostNetworking,
        ["Octopus.Action.KubernetesContainers.PodSecurityFsGroup"] = KubernetesProperties.PodSecurityFsGroup,
        ["Octopus.Action.KubernetesContainers.PodSecurityRunAsGroup"] = KubernetesProperties.PodSecurityRunAsGroup,
        ["Octopus.Action.KubernetesContainers.PodSecurityRunAsUser"] = KubernetesProperties.PodSecurityRunAsUser,
        ["Octopus.Action.KubernetesContainers.PodSecuritySupplementalGroups"] = KubernetesProperties.PodSecuritySupplementalGroups,
        ["Octopus.Action.KubernetesContainers.PodSecurityRunAsNonRoot"] = KubernetesProperties.PodSecurityRunAsNonRoot,
        ["Octopus.Action.KubernetesContainers.PodSecuritySeLinuxLevel"] = KubernetesProperties.PodSecuritySeLinuxLevel,
        ["Octopus.Action.KubernetesContainers.PodSecuritySeLinuxRole"] = KubernetesProperties.PodSecuritySeLinuxRole,
        ["Octopus.Action.KubernetesContainers.PodSecuritySeLinuxType"] = KubernetesProperties.PodSecuritySeLinuxType,
        ["Octopus.Action.KubernetesContainers.PodSecuritySeLinuxUser"] = KubernetesProperties.PodSecuritySeLinuxUser,
        ["Octopus.Action.KubernetesContainers.DeploymentStyle"] = KubernetesProperties.DeploymentStyle,
        ["Octopus.Action.KubernetesContainers.BlueGreenActiveSlot"] = KubernetesProperties.BlueGreenActiveSlot,
        ["Octopus.Action.KubernetesContainers.MaxUnavailable"] = KubernetesProperties.MaxUnavailable,
        ["Octopus.Action.KubernetesContainers.MaxSurge"] = KubernetesProperties.MaxSurge,
        ["Octopus.Action.KubernetesContainers.DeploymentLabels"] = KubernetesProperties.DeploymentLabels,
        ["Octopus.Action.KubernetesContainers.DeploymentAnnotations"] = KubernetesProperties.DeploymentAnnotations,
        ["Octopus.Action.KubernetesContainers.PodAnnotations"] = KubernetesProperties.PodAnnotations,
        ["Octopus.Action.KubernetesContainers.CombinedVolumes"] = KubernetesProperties.CombinedVolumes,
        ["Octopus.Action.KubernetesContainers.ServiceName"] = KubernetesProperties.ServiceName,
        ["Octopus.Action.KubernetesContainers.ServiceType"] = KubernetesProperties.ServiceType,
        ["Octopus.Action.KubernetesContainers.ServiceClusterIp"] = KubernetesProperties.ServiceClusterIp,
        ["Octopus.Action.KubernetesContainers.ServiceAnnotations"] = KubernetesProperties.ServiceAnnotations,
        ["Octopus.Action.KubernetesContainers.ServicePorts"] = KubernetesProperties.ServicePorts,
        ["Octopus.Action.KubernetesContainers.IngressName"] = KubernetesProperties.IngressName,
        ["Octopus.Action.KubernetesContainers.IngressClassName"] = KubernetesProperties.IngressClassName,
        ["Octopus.Action.KubernetesContainers.ConfigMapName"] = KubernetesProperties.ConfigMapName,
        ["Octopus.Action.KubernetesContainers.SecretName"] = KubernetesProperties.SecretName,
        ["Octopus.Action.KubernetesContainers.ObjectStatusCheck"] = KubernetesProperties.ObjectStatusCheck,
        ["Octopus.Action.KubernetesContainers.ObjectStatusCheckTimeout"] = KubernetesProperties.ObjectStatusCheckTimeout,
        ["Octopus.Action.KubernetesContainers.HostAliases"] = KubernetesProperties.HostAliases,
        ["Octopus.Action.KubernetesContainers.Tolerations"] = KubernetesProperties.Tolerations,
        ["Octopus.Action.KubernetesContainers.NodeAffinity"] = KubernetesProperties.NodeAffinity,
        ["Octopus.Action.KubernetesContainers.PodAffinity"] = KubernetesProperties.PodAffinity,
        ["Octopus.Action.KubernetesContainers.PodAntiAffinity"] = KubernetesProperties.PodAntiAffinity,
        ["Octopus.Action.KubernetesContainers.PodSecurityImagePullSecrets"] = KubernetesProperties.PodSecurityImagePullSecrets,
        ["Octopus.Action.KubernetesContainers.PodSecuritySysctls"] = KubernetesProperties.PodSecuritySysctls,
        ["Octopus.Action.KubernetesContainers.DnsConfigOptions"] = KubernetesProperties.DnsConfigOptions,
        [OctopusCustomResourceYaml] = SpecialVariables.Action.KubernetesYaml
    };

    private const string OctopusCustomResourceYaml = "Octopus.Action.KubernetesContainers.CustomResourceYaml";
    private const string OctopusDeploymentWait = "Octopus.Action.KubernetesContainers.DeploymentWait";
    private const string OctopusPodManagementPolicy = "Octopus.Action.KubernetesContainers.PodManagementPolicy";
    private const string OctopusDeploymentResourceType = "Octopus.Action.KubernetesContainers.DeploymentResourceType";

    private static readonly IReadOnlySet<string> SupportedProperties = new HashSet<string>(
        PropertyMap.Keys
            .Concat([
                "Octopus.Action.KubernetesContainers.Containers",
                "Octopus.Action.KubernetesContainers.ConfigMapValues",
                "Octopus.Action.KubernetesContainers.SecretValues",
                "Octopus.Action.KubernetesContainers.IngressAnnotations",
                "Octopus.Action.KubernetesContainers.IngressRules",
                "Octopus.Action.KubernetesContainers.IngressTlsCertificates",
                OctopusImportKubernetesActionMapperSupport.OctopusResourceStatusCheck,
                OctopusImportKubernetesActionMapperSupport.OctopusDeploymentTimeout,
                OctopusImportKubernetesActionMapperSupport.OctopusWaitForJobs,
                "Octopus.Action.Kubernetes.ServerSideApply.Enabled",
                "Octopus.Action.Kubernetes.ServerSideApply.FieldManager",
                "Octopus.Action.Kubernetes.ServerSideApply.ForceConflicts",
                OctopusDeploymentWait
            ]),
        StringComparer.OrdinalIgnoreCase);

    public string OctopusActionType => "Octopus.KubernetesDeployContainers";

    public string SquidActionType => SpecialVariables.ActionTypes.KubernetesDeployContainers;

    public OctopusImportActionMappingResult Map(
        OctopusDeploymentActionDto action,
        OctopusImportActionMappingContext context)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(context);

        var diagnostics = new List<OctopusImportDiagnosticDto>();

        action = OctopusKubernetesContainersFeatures.RemoveDisabledFeatureProperties(action, diagnostics);

        var model = OctopusImportKubernetesActionMapperSupport.CreateActionModel(action, SquidActionType);

        OctopusImportKubernetesActionMapperSupport.AddSimpleMappedProperties(action, model.Properties, PropertyMap);
        OctopusImportKubernetesActionMapperSupport.AddKubernetesExecutionProperties(action, model.Properties);
        AddDeploymentWaitStatusCheck(action, model.Properties, diagnostics);
        AddCustomResourceDiagnostics(action, diagnostics);
        AddNormalizedJsonProperty(action, model.Properties, diagnostics, "Octopus.Action.KubernetesContainers.ConfigMapValues", KubernetesProperties.ConfigMapValues, diagnoseSensitiveConfigMapValues: true);
        AddNormalizedJsonProperty(action, model.Properties, diagnostics, "Octopus.Action.KubernetesContainers.SecretValues", KubernetesProperties.SecretValues);
        AddNormalizedContainers(action, context, model.Properties, diagnostics);
        AddDeploymentSelectorDiagnostic(action, model.Properties, diagnostics);
        OctopusImportKubernetesActionMapperSupport.AddIngressAnnotations(action, model.Properties, diagnostics);
        OctopusImportKubernetesActionMapperSupport.AddIngressRules(action, model.Properties, diagnostics);
        OctopusImportKubernetesActionMapperSupport.AddIngressTlsCertificates(action, model.Properties, diagnostics);
        OctopusImportKubernetesActionMapperSupport.AddUnsupportedPropertyDiagnostics(action, SupportedPropertiesFor(action), diagnostics);

        return new OctopusImportActionMappingResult(model, diagnostics);
    }

    private static void AddDeploymentSelectorDiagnostic(OctopusDeploymentActionDto action, List<ActionPropertyModel> properties, List<OctopusImportDiagnosticDto> diagnostics)
    {
        var mapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties)
            mapped[property.PropertyName] = property.PropertyValue;
        var type = KubernetesPropertyParser.GetProperty(mapped, KubernetesProperties.DeploymentResourceType);
        var style = KubernetesPropertyParser.GetProperty(mapped, KubernetesProperties.DeploymentStyle);

        if ((!string.IsNullOrWhiteSpace(type) && !string.Equals(type, KubernetesResourceTypeValues.Deployment, StringComparison.OrdinalIgnoreCase))
            || string.Equals(style, KubernetesDeploymentStrategyValues.BlueGreen, StringComparison.OrdinalIgnoreCase)
            || !KubernetesPropertyParser.HasNonEmptyJsonValue(mapped, KubernetesProperties.Containers)) return;

        var name = KubernetesPropertyParser.GetProperty(mapped, KubernetesProperties.DeploymentName);
        if (string.IsNullOrWhiteSpace(name)) name = action.Name;

        var yaml = KubernetesPropertyParser.GetProperty(mapped, SpecialVariables.Action.KubernetesYaml);
        var namespaceName = KubernetesPropertyParser.GetNamespace(mapped);
        string reason;

        try
        {
            var labels = DeploymentLabelConfiguration.ReadManifest(yaml, name, namespaceName);
            if (labels != null && !(labels.MatchLabels.TryGetValue("octopusexport", out var value) && value == "OctopusExport")) return;

            reason = labels == null ? "The export does not provide a matching Deployment selector."
                : "The manifest uses octopusexport: OctopusExport, which may differ from the selector on the live Deployment.";
        }
        catch (FormatException ex)
        {
            reason = ex.Message;
        }

        diagnostics.Add(OctopusImportKubernetesActionMapperSupport.Diagnostic(
            OctopusImportCompatibilitySeverity.Warning,
            OctopusImportActionMappingDiagnosticCodes.DeploymentSelectorNeedsReview,
            $"Review the Deployment selector for action '{action.Name}'. {reason} Before updating an existing Deployment, compare its live spec.selector with the generated manifest. Use DeploymentSelector or a single Raw YAML Deployment to preserve the live selector.",
            action));
    }

    // Octopus "Wait for the deployment to succeed" (DeploymentWait=Wait) wins over ResourceStatusCheck:
    // Calamari's ResourceStatusReportScriptWrapper.IsEnabled checks DeploymentWait first and skips its
    // own status check because the legacy rollout wait already runs. Squid has a single status check,
    // so the legacy wait switches it on whatever ResourceStatusCheck (already mapped) says.
    private static void AddDeploymentWaitStatusCheck(OctopusDeploymentActionDto action, List<ActionPropertyModel> properties, List<OctopusImportDiagnosticDto> diagnostics)
    {
        if (!OctopusImportKubernetesActionMapperSupport.TryGetProperty(action, OctopusDeploymentWait, out var wait)) return;
        if (!string.Equals(wait.Trim(), "Wait", StringComparison.OrdinalIgnoreCase)) return;

        properties.RemoveAll(p => string.Equals(p.PropertyName, KubernetesProperties.ObjectStatusCheck, StringComparison.Ordinal));
        OctopusImportKubernetesActionMapperSupport.AddProperty(properties, KubernetesProperties.ObjectStatusCheck, KubernetesBooleanValues.True);

        diagnostics.Add(OctopusImportKubernetesActionMapperSupport.Diagnostic(
            OctopusImportCompatibilitySeverity.Info,
            OctopusImportActionMappingDiagnosticCodes.DeploymentWaitMappedToStatusCheck,
            $"Octopus action '{action.Name}' waits for the deployment to succeed; Squid will wait for the applied resources to become ready.",
            action));
    }

    private static void AddCustomResourceDiagnostics(OctopusDeploymentActionDto action, List<OctopusImportDiagnosticDto> diagnostics)
    {
        if (!OctopusImportKubernetesActionMapperSupport.TryGetProperty(action, OctopusCustomResourceYaml, out var yaml)) return;
        if (!yaml.Contains("OctopusParameters", StringComparison.Ordinal)) return;

        diagnostics.Add(OctopusImportKubernetesActionMapperSupport.Diagnostic(
            OctopusImportCompatibilitySeverity.Warning,
            OctopusImportActionMappingDiagnosticCodes.CustomResourceUsesOctopusParameters,
            $"The custom resource YAML of Octopus action '{action.Name}' iterates the Octopus-only 'OctopusParameters' collection, which Squid does not provide. Review the imported YAML before deploying.",
            action));
    }

    // PodManagementPolicy only affects StatefulSets; for any other resource type Octopus ignores it,
    // so reporting it as "unsupported, omitted" would be a false alarm.
    private static IReadOnlySet<string> SupportedPropertiesFor(OctopusDeploymentActionDto action)
    {
        OctopusImportKubernetesActionMapperSupport.TryGetProperty(action, OctopusDeploymentResourceType, out var resourceType);

        if (string.Equals(resourceType?.Trim(), "StatefulSet", StringComparison.OrdinalIgnoreCase)) return SupportedProperties;

        return new HashSet<string>(SupportedProperties.Append(OctopusPodManagementPolicy), StringComparer.OrdinalIgnoreCase);
    }

    private static void AddNormalizedJsonProperty(
        OctopusDeploymentActionDto action,
        List<ActionPropertyModel> properties,
        List<OctopusImportDiagnosticDto> diagnostics,
        string sourceName,
        string destinationName,
        bool diagnoseSensitiveConfigMapValues = false)
    {
        if (!OctopusImportKubernetesActionMapperSupport.TryGetProperty(action, sourceName, out var raw))
            return;

        var normalized = OctopusImportKubernetesActionMapperSupport.NormalizeStringDictionaryJson(raw, action, sourceName, diagnostics);
        if (diagnoseSensitiveConfigMapValues)
            AddSensitiveConfigMapValueDiagnostics(action, sourceName, normalized, diagnostics);

        OctopusImportKubernetesActionMapperSupport.AddProperty(properties, destinationName, normalized);
    }

    private static void AddSensitiveConfigMapValueDiagnostics(
        OctopusDeploymentActionDto action,
        string sourceName,
        string normalized,
        List<OctopusImportDiagnosticDto> diagnostics)
    {
        var suspiciousEntryCount = CountSuspiciousStringDictionaryEntries(normalized);
        if (suspiciousEntryCount == 0)
            return;

        diagnostics.Add(OctopusImportKubernetesActionMapperSupport.Diagnostic(
            OctopusImportCompatibilitySeverity.Warning,
            OctopusImportActionMappingDiagnosticCodes.SensitiveConfigMapValue,
            $"Octopus Kubernetes ConfigMap property '{sourceName}' on action '{action.Name}' contains {suspiciousEntryCount} value(s) that look sensitive. Move secret or sensitive values to Kubernetes Secret values before relying on the imported action.",
            action));
    }

    private static int CountSuspiciousStringDictionaryEntries(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.Object => doc.RootElement.EnumerateObject()
                    .Count(property => OctopusImportRedaction.ShouldRedactPropertyValue(property.Name, GetString(property.Value))),
                JsonValueKind.Array => doc.RootElement.EnumerateArray()
                    .Count(IsSuspiciousKeyValueElement),
                _ => 0
            };
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static bool IsSuspiciousKeyValueElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        var key = OctopusImportKubernetesActionMapperSupport.GetString(element, "Key")
                  ?? OctopusImportKubernetesActionMapperSupport.GetString(element, "key");
        var value = OctopusImportKubernetesActionMapperSupport.GetString(element, "Value")
                    ?? OctopusImportKubernetesActionMapperSupport.GetString(element, "value");

        return OctopusImportRedaction.ShouldRedactPropertyValue(key, value);
    }

    private static void AddNormalizedContainers(
        OctopusDeploymentActionDto action,
        OctopusImportActionMappingContext context,
        List<ActionPropertyModel> properties,
        List<OctopusImportDiagnosticDto> diagnostics)
    {
        const string sourceName = "Octopus.Action.KubernetesContainers.Containers";

        if (!OctopusImportKubernetesActionMapperSupport.TryGetProperty(action, sourceName, out var raw))
            return;

        try
        {
            using var doc = JsonDocument.Parse(raw);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                diagnostics.Add(OctopusImportKubernetesActionMapperSupport.MalformedJsonDiagnostic(action, sourceName));
                OctopusImportKubernetesActionMapperSupport.AddProperty(properties, KubernetesProperties.Containers, raw);
                return;
            }

            var normalized = new JsonArray();

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                    continue;

                var container = OctopusImportKubernetesActionMapperSupport.Clone(element)?.AsObject() ?? new JsonObject();
                NormalizeContainer(action, context, container, diagnostics);
                normalized.Add(container);
            }

            OctopusImportKubernetesActionMapperSupport.AddProperty(properties, KubernetesProperties.Containers, normalized.ToJsonString());
        }
        catch (JsonException)
        {
            diagnostics.Add(OctopusImportKubernetesActionMapperSupport.MalformedJsonDiagnostic(action, sourceName));
            OctopusImportKubernetesActionMapperSupport.AddProperty(properties, KubernetesProperties.Containers, raw);
        }
    }

    private static void NormalizeContainer(
        OctopusDeploymentActionDto action,
        OctopusImportActionMappingContext context,
        JsonObject container,
        List<OctopusImportDiagnosticDto> diagnostics)
    {
        var containerName = container[KubernetesContainerPayloadProperties.Name]?.GetValue<string>();
        var package = FindPackage(action, containerName);

        if (container[KubernetesContainerPayloadProperties.PackageId] == null
            && !string.IsNullOrWhiteSpace(package?.PackageId))
        {
            container[KubernetesContainerPayloadProperties.PackageId] = package.PackageId;
        }

        var sourceFeedId = GetString(container[KubernetesContainerPayloadProperties.FeedId]);

        if (string.IsNullOrWhiteSpace(sourceFeedId))
            sourceFeedId = package?.FeedId;

        if (string.IsNullOrWhiteSpace(sourceFeedId))
            return;

        if (OctopusImportKubernetesActionMapperSupport.TryResolveFeedId(sourceFeedId, context.IdMap, out var destinationFeedId))
        {
            container[KubernetesContainerPayloadProperties.FeedId] = destinationFeedId;
            return;
        }

        diagnostics.Add(OctopusImportKubernetesActionMapperSupport.Diagnostic(
            OctopusImportCompatibilitySeverity.Blocker,
            OctopusImportActionMappingDiagnosticCodes.MissingFeedMapping,
            $"Octopus Kubernetes container '{containerName ?? string.Empty}' on action '{action.Name}' references feed '{sourceFeedId}', which has not been mapped to a destination Squid feed.",
            action));
    }

    private static OctopusActionPackageDto FindPackage(OctopusDeploymentActionDto action, string containerName)
    {
        var packages = action.Packages ?? [];

        if (!string.IsNullOrWhiteSpace(containerName))
        {
            var named = packages.FirstOrDefault(p => string.Equals(p.Name, containerName, StringComparison.OrdinalIgnoreCase));

            if (named != null)
                return named;
        }

        return packages.Count == 1 ? packages[0] : null;
    }

    private static string GetString(JsonNode node)
        => node switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            JsonValue value when value.TryGetValue<int>(out var number) => number.ToString(),
            _ => null
        };

    private static string GetString(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => null
        };
}
