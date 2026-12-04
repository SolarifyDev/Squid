using ModelContextProtocol.Protocol;
using Squid.Api.Plans;

namespace Squid.Api.Mcp;

/// <summary>A row of the tool table resolved against the route table: the canonical operation it sends (null when the call names one) and the tool as MCP lists it.</summary>
public sealed record McpTool(McpToolDefinition Definition, CanonicalOperation Operation, Tool ProtocolTool);
