using ModelContextProtocol.Protocol;
using Squid.Message.Enums.AiAgents;

namespace Squid.Api.Mcp;

/// <summary>
/// A tool's annotations, derived from the kind of call it sends (<see cref="McpToolDefinition.Kind"/>), never set by hand. All four hints are set
/// explicitly, since a client takes an unset destructive or open-world hint as true. A read changes nothing, so a harness that auto-approves
/// read-only tools lets it run and may retry it.
/// </summary>
public static class McpToolAnnotations
{
    public static ToolAnnotations Of(McpToolDefinition tool) => tool.Kind switch
    {
        AgentCallKind.Read => new ToolAnnotations { Title = tool.Title, ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false },
        _ => throw new InvalidOperationException($"No MCP tool sends a {tool.Kind} call: {tool.Name} cannot be annotated")
    };
}
