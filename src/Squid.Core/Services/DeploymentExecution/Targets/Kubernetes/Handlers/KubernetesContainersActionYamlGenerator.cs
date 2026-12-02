using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Core.Services.DeploymentExecution.Handlers;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

public class KubernetesContainersActionYamlGenerator : IActionYamlGenerator
{
    private static readonly string ContainersActionType = SpecialVariables.ActionTypes.KubernetesDeployContainers;

    private readonly DeploymentResourceGenerator _deployment = new();
    private readonly StatefulSetResourceGenerator _statefulSet = new();
    private readonly DaemonSetResourceGenerator _daemonSet = new();
    private readonly JobResourceGenerator _job = new();
    private readonly ServiceResourceGenerator _service = new();
    private readonly ConfigMapResourceGenerator _configMap = new();
    private readonly IngressResourceGenerator _ingress = new();
    private readonly SecretResourceGenerator _secret = new();
    private readonly BlueGreenResourceGenerator _blueGreen = new();

    public bool CanHandle(DeploymentActionDto action)
    {
        if (action == null)
            return false;

        return string.Equals(action.ActionType, ContainersActionType, StringComparison.OrdinalIgnoreCase);
    }

    public Task<Dictionary<string, byte[]>> GenerateAsync(DeploymentStepDto step, DeploymentActionDto action, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, byte[]>();

        if (!CanHandle(action))
            return Task.FromResult(result);

        var properties = KubernetesPropertyParser.BuildPropertyDictionary(action);

        NormalizeDeploymentName(action, properties);
        ResolveLinkedVolumeReferences(properties);
        AppendDeploymentIdToResourceNames(properties);

        cancellationToken.ThrowIfCancellationRequested();

        var errors = new List<string>();

        var blueGreen = _blueGreen.CanGenerate(properties);
        DeploymentLabelConfiguration labels = null;

        if (blueGreen)
        {
            foreach (var kvp in _blueGreen.GenerateAll(properties))
                result[kvp.Key] = Encoding.UTF8.GetBytes(kvp.Value);
        }
        else if (_statefulSet.CanGenerate(properties))
        {
            AddResource(result, "statefulset.yaml", _statefulSet, properties, errors);
        }
        else if (_daemonSet.CanGenerate(properties))
        {
            AddResource(result, "daemonset.yaml", _daemonSet, properties, errors);
        }
        else if (_job.CanGenerate(properties))
        {
            AddResource(result, "job.yaml", _job, properties, errors);
        }
        else if (_deployment.CanGenerate(properties))
        {
            labels = ResolveDeploymentLabels(properties);
            result["deployment.yaml"] = Encoding.UTF8.GetBytes(_deployment.Generate(properties, new Dictionary<string, string>(), labels));
        }

        // Blue/Green embeds the Service in its script (it owns the slot selector); only report misconfiguration here.
        if (blueGreen)
            ReportIfMisconfigured("service.yaml", _service, properties, errors);
        else if (labels != null && _service.CanGenerate(properties))
            result["service.yaml"] = Encoding.UTF8.GetBytes(_service.Generate(properties, labels.MatchLabels));
        else
            AddResource(result, "service.yaml", _service, properties, errors);
        AddResource(result, "configmap.yaml", _configMap, properties, errors);
        AddResource(result, "ingress.yaml", _ingress, properties, errors);
        AddResource(result, "secret.yaml", _secret, properties, errors);
        AddCustomResource(result, properties);

        if (errors.Count > 0)
            throw new ResourceGenerationException(errors);

        return Task.FromResult(result);
    }

    private static DeploymentLabelConfiguration ResolveDeploymentLabels(Dictionary<string, string> properties)
    {
        var name = KubernetesPropertyParser.GetProperty(properties, KubernetesProperties.DeploymentName);
        var namespaceName = KubernetesPropertyParser.GetNamespace(properties);

        try { return DeploymentLabelConfiguration.Resolve(properties, name, namespaceName); }
        catch (FormatException ex)
        {
            throw new ResourceGenerationException([$"Cannot preserve the selector for Deployment '{namespaceName}/{name}': {ex.Message} For an existing Deployment, use its live spec.selector."]);
        }
    }

    private static void NormalizeDeploymentName(DeploymentActionDto action, Dictionary<string, string> properties)
    {
        const string key = KubernetesProperties.DeploymentName;

        if (!properties.TryGetValue(key, out var name) || string.IsNullOrWhiteSpace(name))
            properties[key] = action.Name;
    }

    private static void ResolveLinkedVolumeReferences(Dictionary<string, string> properties)
    {
        if (!properties.TryGetValue(KubernetesProperties.CombinedVolumes, out var json) || string.IsNullOrWhiteSpace(json))
            return;

        var configMapName = KubernetesPropertyParser.GetProperty(properties, KubernetesProperties.ConfigMapName);
        var secretName = KubernetesPropertyParser.GetProperty(properties, KubernetesProperties.SecretName);

        try
        {
            var volumes = JsonNode.Parse(json)?.AsArray();
            if (volumes == null) return;

            var modified = false;

            foreach (var volume in volumes)
            {
                if (volume == null) continue;

                var mode = volume[KubernetesVolumePayloadProperties.ResourceNameMode]?.GetValue<string>();
                if (!string.Equals(mode, KubernetesVolumeResourceNameModes.LinkedResource, StringComparison.OrdinalIgnoreCase))
                    continue;

                var refName = volume[KubernetesVolumePayloadProperties.ReferenceName]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(refName))
                    continue;

                var type = volume[KubernetesVolumePayloadProperties.Type]?.GetValue<string>();
                string resolvedName = null;

                if (string.Equals(type, KubernetesVolumeTypeValues.ConfigMap, StringComparison.OrdinalIgnoreCase))
                    resolvedName = configMapName;
                else if (string.Equals(type, KubernetesVolumeTypeValues.Secret, StringComparison.OrdinalIgnoreCase))
                    resolvedName = secretName;

                if (string.IsNullOrWhiteSpace(resolvedName))
                    continue;

                volume[KubernetesVolumePayloadProperties.ReferenceName] = resolvedName;
                modified = true;
            }

            if (modified)
                properties[KubernetesProperties.CombinedVolumes] = volumes.ToJsonString();
        }
        catch { /* malformed JSON — skip resolution */ }
    }

    private static void AppendDeploymentIdToResourceNames(Dictionary<string, string> properties)
    {
        var suffix = KubernetesPropertyParser.GetProperty(properties, KubernetesProperties.DeploymentIdSuffix);
        if (string.IsNullOrWhiteSpace(suffix)) return;

        var configMapBaseName = KubernetesPropertyParser.GetProperty(properties, KubernetesProperties.ConfigMapName);
        var secretBaseName = KubernetesPropertyParser.GetProperty(properties, KubernetesProperties.SecretName);

        AppendSuffix(properties, KubernetesProperties.ConfigMapName, suffix);
        AppendSuffix(properties, KubernetesProperties.SecretName, suffix);

        RewriteContainerReferences(properties, configMapBaseName, secretBaseName, suffix);
        RewriteVolumeReferences(properties, configMapBaseName, secretBaseName, suffix);
    }

    private static void AppendSuffix(Dictionary<string, string> properties, string nameKey, string suffix)
    {
        var name = KubernetesPropertyParser.GetProperty(properties, nameKey);
        if (string.IsNullOrWhiteSpace(name)) return;

        properties[nameKey] = $"{name}-{suffix}";
    }

    private static void RewriteContainerReferences(Dictionary<string, string> properties, string configMapBaseName, string secretBaseName, string suffix)
    {
        if (!properties.TryGetValue(KubernetesProperties.Containers, out var json) || string.IsNullOrWhiteSpace(json))
            return;

        try
        {
            var containers = JsonNode.Parse(json)?.AsArray();
            if (containers == null) return;

            var modified = false;

            foreach (var container in containers)
            {
                if (container == null) continue;

                modified |= RewriteEnvFromNames(container, KubernetesContainerPayloadProperties.ConfigMapEnvFromSource, configMapBaseName, suffix);
                modified |= RewriteEnvFromNames(container, KubernetesContainerPayloadProperties.SecretEnvFromSource, secretBaseName, suffix);
                modified |= RewriteEnvVarSourceNames(container, KubernetesContainerPayloadProperties.ConfigMapEnvironmentVariables, configMapBaseName, suffix);
                modified |= RewriteEnvVarSourceNames(container, KubernetesContainerPayloadProperties.SecretEnvironmentVariables, secretBaseName, suffix);
            }

            if (modified)
                properties[KubernetesProperties.Containers] = containers.ToJsonString();
        }
        catch { /* malformed JSON — skip rewriting, parser will handle gracefully */ }
    }

    /// <summary>
    /// Whether a container envFrom / env valueFrom reference names the step's own ConfigMap or Secret
    /// (<paramref name="stepResourceName"/>): an exact ordinal match. Any other name is an externally
    /// managed resource. Shared with the Octopus import so its diagnostics use the same identity rule.
    /// </summary>
    internal static bool IsStepResourceReference(string referenceName, string stepResourceName) => !string.IsNullOrWhiteSpace(stepResourceName) && string.Equals(referenceName, stepResourceName, StringComparison.Ordinal);

    private static bool RewriteEnvFromNames(JsonNode container, string arrayKey, string baseName, string suffix)
    {
        if (string.IsNullOrWhiteSpace(baseName)) return false;

        var array = container[arrayKey]?.AsArray();
        if (array == null) return false;

        var versionedName = $"{baseName}-{suffix}";
        var modified = false;

        foreach (var item in array)
        {
            if (item == null) continue;

            var name = item[KubernetesContainerEnvFromPayloadProperties.Name]?.GetValue<string>();
            if (!IsStepResourceReference(name, baseName)) continue;

            item[KubernetesContainerEnvFromPayloadProperties.Name] = versionedName;
            modified = true;
        }

        return modified;
    }

    private static bool RewriteEnvVarSourceNames(JsonNode container, string arrayKey, string baseName, string suffix)
    {
        if (string.IsNullOrWhiteSpace(baseName)) return false;

        var array = container[arrayKey]?.AsArray();
        if (array == null) return false;

        var versionedName = $"{baseName}-{suffix}";
        var modified = false;

        foreach (var item in array)
        {
            if (item == null) continue;

            var sourceName = item[KubernetesContainerEnvVarSourcePayloadProperties.Value]?.GetValue<string>();
            if (!IsStepResourceReference(sourceName, baseName)) continue;

            item[KubernetesContainerEnvVarSourcePayloadProperties.Value] = versionedName;
            modified = true;
        }

        return modified;
    }

    private static void RewriteVolumeReferences(Dictionary<string, string> properties, string configMapBaseName, string secretBaseName, string suffix)
    {
        if (!properties.TryGetValue(KubernetesProperties.CombinedVolumes, out var json) || string.IsNullOrWhiteSpace(json))
            return;

        try
        {
            var volumes = JsonNode.Parse(json)?.AsArray();
            if (volumes == null) return;

            var modified = false;

            foreach (var volume in volumes)
            {
                if (volume == null) continue;

                var volumeType = volume[KubernetesVolumePayloadProperties.Type]?.GetValue<string>();
                var refName = volume[KubernetesVolumePayloadProperties.ReferenceName]?.GetValue<string>();

                if (string.Equals(volumeType, KubernetesVolumeTypeValues.ConfigMap, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(refName, configMapBaseName, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(configMapBaseName))
                {
                    volume[KubernetesVolumePayloadProperties.ReferenceName] = $"{configMapBaseName}-{suffix}";
                    modified = true;
                }
                else if (string.Equals(volumeType, KubernetesVolumeTypeValues.Secret, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(refName, secretBaseName, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(secretBaseName))
                {
                    volume[KubernetesVolumePayloadProperties.ReferenceName] = $"{secretBaseName}-{suffix}";
                    modified = true;
                }
            }

            if (modified)
                properties[KubernetesProperties.CombinedVolumes] = volumes.ToJsonString();
        }
        catch { /* malformed JSON — skip rewriting */ }
    }

    // Free-form custom resource YAML (Octopus "Custom resource" feature) is applied verbatim after
    // variable expansion — Squid does not template it, so it is never subject to name suffixing.
    internal const string CustomResourceFileName = "customresource.yaml";

    private static void AddCustomResource(Dictionary<string, byte[]> result, Dictionary<string, string> properties)
    {
        if (!properties.TryGetValue(SpecialVariables.Action.KubernetesYaml, out var yaml) || string.IsNullOrWhiteSpace(yaml)) return;

        result[CustomResourceFileName] = Encoding.UTF8.GetBytes(yaml);
    }

    private static void AddResource(Dictionary<string, byte[]> result, string fileName, IKubernetesResourceGenerator generator, Dictionary<string, string> properties, List<string> errors)
    {
        if (!generator.CanGenerate(properties))
        {
            ReportIfMisconfigured(fileName, generator, properties, errors);
            return;
        }

        var yaml = generator.Generate(properties);

        if (!string.IsNullOrWhiteSpace(yaml))
            result[fileName] = Encoding.UTF8.GetBytes(yaml);
    }

    private static void ReportIfMisconfigured(string fileName, IKubernetesResourceGenerator generator, Dictionary<string, string> properties, List<string> errors)
    {
        if (!generator.CanGenerate(properties) && generator.IsConfigured(properties))
            errors.Add($"Resource \"{fileName}\" is configured but could not be generated — verify that its property values are valid JSON");
    }
}
