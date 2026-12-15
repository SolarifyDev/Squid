using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Mcp;

namespace Squid.Api.Assistant;

/// <summary>The arguments the model wrote as the invoker takes them, with the space forced to the call's own: a <c>spaceId</c> the model wrote (in any case) is dropped, never trusted.</summary>
public static class AssistantToolArguments
{
    public static Dictionary<string, JsonElement> Of(string tool, string argumentsJson, int spaceId)
    {
        var given = Parse(tool, argumentsJson);

        foreach (var key in given.Select(p => p.Key).Where(IsSpaceId).ToList()) given.Remove(key);

        given[McpToolCatalog.SpaceIdArgument] = JsonSerializer.SerializeToNode(spaceId);

        return given.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
    }

    private static bool IsSpaceId(string name) => string.Equals(name, McpToolCatalog.SpaceIdArgument, StringComparison.OrdinalIgnoreCase);

    private static JsonObject Parse(string tool, string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return new JsonObject();

        try
        {
            return JsonNode.Parse(argumentsJson) as JsonObject ?? throw new AssistantToolArgumentsInvalidException(tool, "the value is not an object");
        }
        catch (JsonException ex)
        {
            throw new AssistantToolArgumentsInvalidException(tool, ex.Message);
        }
    }
}
