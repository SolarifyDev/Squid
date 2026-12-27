using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Message.Constants;

namespace Squid.Core.Services.Apps;

/// <summary>A stored step property that can name packages, with the project it belongs to.</summary>
public sealed record AppPackageProperty(int ProjectId, int ActionId, string Name, string Value);

/// <summary>A variable a project can fill a package id from.</summary>
public sealed record AppPackageVariable(int ProjectId, string Name, string Value);

/// <summary>Reads which packages of a feed process steps name: by the step's own package or chart, and by its containers.</summary>
public static partial class AppPackageReferences
{
    public static readonly string[] PropertyNames = [SpecialVariables.Action.PackageFeedId, SpecialVariables.Action.PackageId, KubernetesProperties.Containers];

    /// <summary>The package ids of the feed, as they are written: one may be a variable (<c>#{AppPackage}</c>).</summary>
    public static IEnumerable<(int ProjectId, string PackageId)> Read(IEnumerable<AppPackageProperty> properties, int feedId)
    {
        return properties.GroupBy(p => (p.ProjectId, p.ActionId)).SelectMany(action => OfStep(action.ToList(), feedId).Concat(OfContainers(action, feedId)).Select(id => (action.Key.ProjectId, id.Trim())));
    }

    public static bool IsTemplate(string packageId) => packageId.Contains("#{", StringComparison.Ordinal);

    /// <summary>
    /// Whether a known value of the project's variables makes the template this package. A variable nobody gave a readable value, a filter or a condition is not known, and then the answer is no.
    /// </summary>
    public static bool CanBecome(string template, string packageId, ILookup<string, string> valuesByName)
    {
        var pattern = string.Concat(VariablePattern().Split(template).Select((part, i) => i % 2 == 0 ? Regex.Escape(part) : AnyOf(valuesByName[part.Trim()])));

        return Regex.IsMatch(packageId, $@"\A(?:{pattern})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    private static IEnumerable<string> OfStep(List<AppPackageProperty> action, int feedId)
    {
        var packageId = action.FirstOrDefault(p => p.Name == SpecialVariables.Action.PackageId)?.Value;

        return IsFeed(action.FirstOrDefault(p => p.Name == SpecialVariables.Action.PackageFeedId)?.Value, feedId) && !string.IsNullOrWhiteSpace(packageId) ? [packageId] : [];
    }

    private static IEnumerable<string> OfContainers(IEnumerable<AppPackageProperty> action, int feedId)
    {
        var json = action.FirstOrDefault(p => p.Name == KubernetesProperties.Containers)?.Value;

        if (string.IsNullOrWhiteSpace(json)) return [];

        try
        {
            using var document = JsonDocument.Parse(json);

            return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object && IsFeed(Text(c, KubernetesContainerPayloadProperties.FeedId), feedId)).Select(c => Text(c, KubernetesContainerPayloadProperties.PackageId)).Where(id => !string.IsNullOrWhiteSpace(id)).ToList() : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Text(JsonElement container, string name) => container.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

    private static bool IsFeed(string value, int feedId) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id == feedId;

    // An empty alternation would match the empty text; a class without members matches nothing.
    private static string AnyOf(IEnumerable<string> values)
    {
        var known = values.Select(Regex.Escape).ToList();

        return known.Count == 0 ? @"[^\s\S]" : $"(?:{string.Join('|', known)})";
    }

    [GeneratedRegex(@"#\{([^{}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex VariablePattern();
}
