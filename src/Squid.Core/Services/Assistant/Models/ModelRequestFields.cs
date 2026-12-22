using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Settings;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>Merges the settings' extra request fields into a request body, the way a JSON merge patch (RFC 7396) does: an object is merged into the body's own, any other value replaces it, and a null removes the field.</summary>
public static class ModelRequestFields
{
    /// <summary>Applies <paramref name="extra"/> (null or empty changes nothing) and leaves the members the assistant owns (<see cref="AssistantModelOptionCatalog.ForbiddenRequestFields"/>) as they are, even if saved settings name them.</summary>
    public static JsonObject Merge(JsonObject body, JsonObject extra)
    {
        if (extra == null) return body;

        foreach (var (name, value) in extra.ToList())
        {
            if (!AssistantModelOptionCatalog.IsForbidden(name)) Apply(body, name, value);
        }

        return body;
    }

    private static void Apply(JsonObject target, string name, JsonNode value)
    {
        if (value == null)
            target.Remove(name);
        else if (value is JsonObject patch && target[name] is JsonObject existing)
            MergeObject(existing, patch);
        else
            target[name] = value.DeepClone();
    }

    private static void MergeObject(JsonObject target, JsonObject patch)
    {
        foreach (var (name, value) in patch.ToList()) Apply(target, name, value);
    }
}
