using ModelContextProtocol.Protocol;

namespace Squid.Api.Mcp;

/// <summary>
/// Runs one MCP tool call as the caller of the HTTP request it came in on (resolve it from that request's services): binds the arguments to the
/// tool's canonical operation, sends that one message through the Mediator pipe as a submitted call, and answers the tool result. When a plan
/// needs a person's confirmation and the request lets the server ask, it throws the SDK's <c>InputRequiredException</c> to ask through MRTR.
/// </summary>
public interface IMcpToolInvoker
{
    Task<CallToolResult> InvokeAsync(McpTool tool, McpToolRequest request, CancellationToken ct);
}
