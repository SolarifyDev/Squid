using ModelContextProtocol.Protocol;
using Squid.Api.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// A row of the tool table resolved against the route table: the canonical operation it sends (null when the call names one), the tool as MCP
/// lists it and, for a tool that previews one command as a plan, the canonical operation of that command (its arguments are that operation's).
/// </summary>
public sealed record McpTool(McpToolDefinition Definition, CanonicalOperation Operation, Tool ProtocolTool, CanonicalOperation Planned = null);
