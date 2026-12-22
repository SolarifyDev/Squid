using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Json;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Outcomes;

/// <summary>The publish outcomes kept in a deployment task's free-form <c>JSON</c> column (no schema change), one per target. Whatever else the object holds is kept.</summary>
public static class PublishOutcomeJson
{
    public const string JsonKey = "squidPublishOutcomes";

    public static List<PublishOutcome> Read(string json)
    {
        try
        {
            return ParseObject(json)?[JsonKey]?.Deserialize<List<PublishOutcome>>(SquidJsonDefaults.CaseInsensitive) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The JSON with this target's outcome in it, in place of the one it had.</summary>
    public static string With(string json, PublishOutcome outcome)
    {
        var root = ParseObject(json) ?? new JsonObject();
        var others = Read(json).Where(o => o.MachineId != outcome.MachineId);

        root[JsonKey] = JsonSerializer.SerializeToNode(others.Append(outcome).ToList());

        return root.ToJsonString();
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
}
