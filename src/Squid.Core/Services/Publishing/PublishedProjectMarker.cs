using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>
/// What marks a project as created by publishing a package, kept in the project's free-form <c>Json</c> column (no schema change): which package it runs, which recipe
/// made its process, and a fingerprint of the plan that process was built from. Publishing again compares the fingerprint, so an unchanged plan leaves the process alone.
/// A project whose <c>Json</c> is anything else (an Octopus import, an empty string) has no marker.
/// </summary>
public sealed record PublishedProjectMarker(string PackageId, string Recipe, string PlanHash)
{
    public const string JsonKey = "squidPublish";

    /// <summary>Beside the marker and not in it: an older server writes the marker anew without what it does not know, and keeps everything else.</summary>
    public const string DockerfileKey = "squidPublishDockerfile";

    /// <summary>Beside the marker, as <see cref="DockerfileKey"/>.</summary>
    public const string RuntimeKey = "squidPublishRuntime";

    private const string PartsKey = "parts";

    /// <summary>The step property that marks a process step as built by publishing; steps without it were added by a person and are never replaced by a publish.</summary>
    public const string OwnedStepProperty = "Squid.Publish.Owned";

    private const string StepsHashKey = "stepsHash";
    private const string StepsKey = "steps";
    private const string StepsOfAPerson = "person";

    /// <summary>The fingerprint without the roles; null for a project last published before there was one.</summary>
    public string StepsHash { get; init; }

    /// <summary>A person changed the steps and said they stay. The recipe and the fingerprints are still those the steps were made with.</summary>
    public bool KeepsSteps { get; init; }

    /// <summary>The parts the app was last published with. Null: it never had any, and nothing is written about them. Empty: it had some and is one program now.</summary>
    public IReadOnlyList<AppPart> Parts { get; init; }

    /// <summary>The SHA-256 of the Dockerfile the app was given. Null: it never had one, and nothing is written about it. Empty: it had one, and has none now. The text itself is in the app's steps, and an older server can have left it out of them.</summary>
    public string DockerfileSha256 { get; init; }

    /// <summary>What the app was last built with (see <see cref="BuildRuntime"/>), so that a newer default of Squid's moves no app that is there. Null: Squid never built it, and nothing is written about it.</summary>
    public string Runtime { get; init; }

    public string ToJson() => ToJson(null);

    /// <summary>
    /// The project's Json with this marker in it. Whatever else the object holds (the project description the web app keeps there, an import's metadata) is kept; a Json that is empty
    /// or is not an object has nothing to keep and becomes just the marker.
    /// </summary>
    public string ToJson(string existingJson)
    {
        var root = ParseObject(existingJson) ?? new JsonObject();

        var marker = new JsonObject { ["packageId"] = PackageId, ["recipe"] = Recipe, ["planHash"] = PlanHash };

        if (StepsHash != null) marker[StepsHashKey] = StepsHash;
        if (KeepsSteps) marker[StepsKey] = StepsOfAPerson;
        if (Parts != null) marker[PartsKey] = PartsJson.WriteNode(Parts);

        root[JsonKey] = marker;

        if (DockerfileSha256 != null) root[DockerfileKey] = DockerfileSha256;
        if (Runtime != null) root[RuntimeKey] = Runtime;

        return root.ToJsonString();
    }

    /// <summary>
    /// The Json somebody sent for a project, with the marker the project has: only publishing writes it, so a request neither adds, changes nor removes it. Everything else stays as sent,
    /// and a Json whose marker is right already is not touched at all. No Json is not an empty one: it stays none, and the database refuses it as it always did, rather than losing the description.
    /// </summary>
    public static string Keep(string sentJson, string storedJson)
    {
        if (sentJson == null) return null;

        return Keep(Keep(Keep(sentJson, storedJson, JsonKey), storedJson, DockerfileKey), storedJson, RuntimeKey);
    }

    private static string Keep(string sentJson, string storedJson, string key)
    {
        var stored = RawValues(storedJson, key).LastOrDefault();

        if (RawValues(sentJson, key).SequenceEqual(stored == null ? [] : [stored])) return sentJson;

        return WithRawValue(sentJson, key, stored);
    }

    private static List<string> RawValues(string json, string key) => Read(json, root => root.EnumerateObject().Where(p => p.NameEquals(key)).Select(p => p.Value.GetRawText()).ToList()) ?? [];

    private static string WithRawValue(string json, string key, string value)
    {
        var parts = Read(json, root => root.EnumerateObject().Where(p => !p.NameEquals(key)).Select(p => $"{NameOf(p)}:{p.Value.GetRawText()}").ToList()) ?? [];

        if (value != null) parts.Add($"\"{key}\":{value}");

        return $"{{{string.Join(',', parts)}}}";
    }

    private static string NameOf(JsonProperty property) => $"\"{JsonEncodedText.Encode(property.Name, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";

    // Null when the Json holds no object.
    private static List<string> Read(string json, Func<JsonElement, List<string>> read)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var document = JsonDocument.Parse(json);

            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject ParseObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PublishedProjectMarker TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var document = JsonDocument.Parse(json);

            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(JsonKey, out var node) ? FromNode(node, document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PublishedProjectMarker FromNode(JsonElement node, JsonElement root)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;

        var packageId = Text(node, "packageId");

        return string.IsNullOrEmpty(packageId) ? null : new PublishedProjectMarker(packageId, Text(node, "recipe"), Text(node, "planHash")) { StepsHash = Text(node, StepsHashKey), KeepsSteps = Text(node, StepsKey) == StepsOfAPerson, Parts = PartsOf(node), DockerfileSha256 = Text(root, DockerfileKey), Runtime = Text(root, RuntimeKey) };
    }

    private static List<AppPart> PartsOf(JsonElement node) => node.TryGetProperty(PartsKey, out var parts) ? PartsJson.Read(parts) : null;

    private static string Text(JsonElement node, string name) => node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
