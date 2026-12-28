using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>A list of parts as it is stored, with the project and with every release.</summary>
internal static class PartsJson
{
    /// <summary>The property of the step that runs an app of several parts: the whole list, empty for an app that had parts and is one program now. Releases made before Squid ran parts have none.</summary>
    public const string Property = "Squid.Publish.Parts";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The list for the property of a step. A deployment puts variables into every property, wherever it finds <c>#{</c>, and a command may hold that: written so, it is the same JSON and nothing is ever put in, no secret either.
    /// </summary>
    public static string Write(IReadOnlyList<AppPart> parts) => JsonSerializer.Serialize(parts, Options).Replace("#", "\\u0023");

    public static JsonNode WriteNode(IReadOnlyList<AppPart> parts) => JsonSerializer.SerializeToNode(parts, Options);

    public static List<AppPart> Read(JsonElement parts) => parts.Deserialize<List<AppPart>>(Options);

    /// <summary>Null when it is no list of parts: somebody wrote something else there.</summary>
    public static List<AppPart> TryRead(string parts)
    {
        try
        {
            return parts == null ? null : JsonSerializer.Deserialize<List<AppPart>>(parts, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
