using System.Text.Json.Nodes;
using Squid.Api.Mcp;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>The tools offered to the model: those <see cref="AssistantToolAllowlist"/> allows, each with the description and input schema the MCP catalog has. The <c>spaceId</c> argument is left out of every schema: the space is the conversation's, forced by the executor whatever the model writes.</summary>
public static class AssistantModelTools
{
    public static IReadOnlyList<ModelToolDefinition> From(IEnumerable<McpTool> tools) => tools.Where(t => AssistantToolAllowlist.Allows(t.Definition)).Select(Define).ToList();

    private static ModelToolDefinition Define(McpTool tool) => new(tool.ProtocolTool.Name, tool.ProtocolTool.Description ?? string.Empty, WithoutSpace(tool.ProtocolTool.InputSchema.GetRawText()));

    private static string WithoutSpace(string schemaJson)
    {
        var schema = JsonNode.Parse(schemaJson)!.AsObject();

        if (schema["properties"] is JsonObject properties) RemoveSpace(properties);

        if (schema["required"] is JsonArray required) schema["required"] = new JsonArray(required.Where(r => !IsSpace(r?.GetValue<string>())).Select(r => r!.DeepClone()).ToArray());

        return schema.ToJsonString();
    }

    private static void RemoveSpace(JsonObject properties)
    {
        foreach (var name in properties.Select(p => p.Key).Where(IsSpace).ToList()) properties.Remove(name);
    }

    private static bool IsSpace(string name) => string.Equals(name, McpToolCatalog.SpaceIdArgument, StringComparison.OrdinalIgnoreCase);
}
