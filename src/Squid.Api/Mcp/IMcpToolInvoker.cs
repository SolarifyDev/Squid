using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Squid.Api.Mcp;

/// <summary>
/// Runs one MCP tool call as the caller of the HTTP request it came in on (resolve it from that request's services): binds the arguments to the
/// tool's canonical operation, sends that one message through the Mediator pipe as a submitted call, and answers the tool result.
/// </summary>
public interface IMcpToolInvoker
{
    Task<CallToolResult> InvokeAsync(McpTool tool, IDictionary<string, JsonElement> arguments, CancellationToken ct);
}
