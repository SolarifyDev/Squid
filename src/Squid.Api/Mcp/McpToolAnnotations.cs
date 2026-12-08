using ModelContextProtocol.Protocol;
using Squid.Core.Services.Messaging;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;

namespace Squid.Api.Mcp;

/// <summary>
/// A tool's annotations, derived from the kind of call it sends (<see cref="McpToolDefinition.Kind"/>), never set by hand. All four hints are set
/// explicitly, since a client takes an unset destructive or open-world hint as true. A read (a plan preview included: it is a dry run that writes
/// nothing) changes nothing, so a harness that auto-approves read-only tools lets it run and may retry it. The apply of a plan changes state,
/// may delete and reaches deployment targets, so a harness asks before it; it is idempotent because every apply carries an idempotency key (the
/// caller's, or one derived from the plan token), so the same call again replays instead of running twice. A tool may send a direct change
/// only when the change is Low risk (it changes no deployment and deletes nothing): it is not read-only, not destructive, closed-world, and
/// idempotent because it carries an idempotency key (the caller's, or one derived from its arguments). Any other direct change is refused here,
/// so such a row stops the host from starting.
/// </summary>
public static class McpToolAnnotations
{
    public static ToolAnnotations Of(McpToolDefinition tool) => tool.Kind switch
    {
        AgentCallKind.Read => new ToolAnnotations { Title = tool.Title, ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false },
        AgentCallKind.PlanApply => new ToolAnnotations { Title = tool.Title, ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = true },
        AgentCallKind.Direct when MessageMetadata.RiskOf(tool.MessageType) == ChangeRisk.Low => new ToolAnnotations { Title = tool.Title, ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false },
        _ => throw new InvalidOperationException($"No MCP tool sends a {tool.Kind} call: {tool.Name} cannot be annotated")
    };
}
