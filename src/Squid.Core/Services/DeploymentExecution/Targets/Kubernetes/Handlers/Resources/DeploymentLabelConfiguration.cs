using System.Text;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Message.Constants;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

internal sealed record DeploymentLabelConfiguration(
    Dictionary<string, string> DeploymentLabels,
    Dictionary<string, string> MatchLabels,
    Dictionary<string, string> PodLabels)
{
    internal static DeploymentLabelConfiguration Resolve(Dictionary<string, string> properties, string name, string namespaceName)
    {
        // Custom Resource still applies as its own file. Resolve its identity after variable
        // expansion so two manifests for the same Deployment use the same immutable selector.
        var source = ReadManifest(KubernetesPropertyParser.GetProperty(properties, SpecialVariables.Action.KubernetesYaml), name, namespaceName);
        var hasSelector = properties.TryGetValue(KubernetesProperties.DeploymentSelector, out var selector);
        var hasPodLabels = properties.TryGetValue(KubernetesProperties.PodTemplateLabels, out var podLabels);

        if (source == null && !hasSelector && !hasPodLabels) return null;

        var deploymentLabels = KubernetesPropertyParser.ParseStringDictionaryProperty(properties, KubernetesProperties.DeploymentLabels);
        var matchLabels = hasSelector ? ReadSelector(ParseProperty(selector, "DeploymentSelector")) : source?.MatchLabels;

        if (matchLabels == null)
            throw new FormatException("PodTemplateLabels requires an explicit DeploymentSelector or a matching Deployment manifest.");

        if (source != null && !SameLabels(matchLabels, source.MatchLabels))
            throw new FormatException("DeploymentSelector differs from spec.selector in the matching Custom Resource Deployment. Use the same selector in both sources.");

        var templateLabels = hasPodLabels ? ReadLabels(ParseProperty(podLabels, "PodTemplateLabels"), "PodTemplateLabels")
            : source?.PodLabels ?? matchLabels;

        ValidatePodLabels(matchLabels, templateLabels);

        if (deploymentLabels.Count == 0 && source != null) deploymentLabels = source.DeploymentLabels;

        return new DeploymentLabelConfiguration(deploymentLabels, matchLabels, templateLabels);
    }

    internal static DeploymentLabelConfiguration ReadManifest(string yaml, string name, string namespaceName)
    {
        if (string.IsNullOrWhiteSpace(yaml) || string.IsNullOrWhiteSpace(name)) return null;

        var stream = new YamlStream();

        try { stream.Load(new StringReader(yaml)); }
        catch (YamlException) { return null; } // Custom Resource retains its own apply/validation path.

        var matches = stream.Documents.Select(d => d.RootNode).OfType<YamlMappingNode>()
            .Where(d => IsMatchingDeployment(d, name, namespaceName)).Take(2).ToList();

        if (matches.Count == 0) return null;
        if (matches.Count > 1) throw new FormatException("Multiple Custom Resource documents define this Deployment.");

        var deployment = matches[0];
        var spec = Child(deployment, "spec");
        var selector = ReadSelector(Child(spec, "selector"));
        var labels = ReadLabels(Child(Child(Child(spec, "template"), "metadata"), "labels"), "spec.template.metadata.labels");
        ValidatePodLabels(selector, labels);

        return new DeploymentLabelConfiguration(
            ReadLabels(Child(Child(deployment, "metadata"), "labels"), "metadata.labels"), selector, labels);
    }

    private static bool IsMatchingDeployment(YamlMappingNode document, string name, string namespaceName)
    {
        if (Scalar(Child(document, "kind")) != "Deployment" || Scalar(Child(document, "apiVersion")) != "apps/v1") return false;

        var metadata = Child(document, "metadata");
        var documentNamespace = Scalar(Child(metadata, "namespace"));

        return Scalar(Child(metadata, "name")) == name
            && (string.IsNullOrEmpty(documentNamespace) || documentNamespace == namespaceName);
    }

    private static YamlNode ParseProperty(string value, string name)
    {
        var stream = new YamlStream();
        try { stream.Load(new StringReader(value ?? string.Empty)); }
        catch (YamlException) { throw new FormatException($"{name} must be a single valid mapping."); }

        return stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode mapping
            ? mapping : throw new FormatException($"{name} must be a single valid mapping.");
    }

    private static Dictionary<string, string> ReadSelector(YamlNode node)
    {
        if (node is not YamlMappingNode mapping || mapping.Children.Keys.Any(k => Scalar(k) is not ("matchLabels" or "matchExpressions")))
            throw new FormatException("spec.selector must contain an explicit matchLabels mapping.");

        if (Child(mapping, "matchExpressions") is { } expressions && expressions is not YamlSequenceNode { Children.Count: 0 })
            throw new FormatException("spec.selector.matchExpressions requires a Raw YAML step to preserve the full selector.");

        var labels = ReadLabels(Child(mapping, "matchLabels"), "spec.selector.matchLabels");

        return labels.Count > 0 ? labels : throw new FormatException("spec.selector.matchLabels must contain at least one label.");
    }

    private static Dictionary<string, string> ReadLabels(YamlNode node, string field)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node == null) return labels;

        if (node is not YamlMappingNode mapping)
            throw new FormatException($"{field} must be a label mapping.");

        foreach (var (key, value) in mapping.Children)
        {
            var label = Scalar(key);
            if (string.IsNullOrWhiteSpace(label) || Scalar(value) is not { } text || !labels.TryAdd(label, text))
                throw new FormatException($"{field} must contain unique keys with scalar label values.");
        }

        return labels;
    }

    private static bool SameLabels(Dictionary<string, string> left, Dictionary<string, string> right)
        => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private static void ValidatePodLabels(Dictionary<string, string> selector, Dictionary<string, string> labels)
    {
        if (!selector.All(pair => labels.TryGetValue(pair.Key, out var value) && value == pair.Value))
            throw new FormatException("Pod template labels must include all of spec.selector.matchLabels with the same values.");
    }

    private static YamlNode Child(YamlNode node, string key)
        => node is YamlMappingNode mapping && mapping.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string Scalar(YamlNode node) => (node as YamlScalarNode)?.Value;

    internal static void AppendLabels(StringBuilder sb, string indent, IReadOnlyDictionary<string, string> labels)
    {
        foreach (var (key, value) in labels)
            sb.AppendLine($"{indent}{YamlSafeScalar.Escape(key)}: {YamlSafeScalar.Escape(value)}");
    }
}
