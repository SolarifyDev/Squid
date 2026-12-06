using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Squid.Api.Mcp;

/// <summary>
/// One tool call as the invoker takes it: its arguments; whether the server may ask the client for a person's input on this request
/// (<see cref="CanElicit"/>: the request declared MRTR and form elicitation); whether it may send the person to a Squid page instead
/// (<see cref="CanElicitUrl"/>: MRTR and URL elicitation, how a secret is asked for); and, on a call that comes back after the server asked, the
/// request state the server handed out and the answers (MRTR). The state and answers come from the client, so they are untrusted until checked.
/// </summary>
public sealed record McpToolRequest(IDictionary<string, JsonElement> Arguments, bool CanElicit = false, string RequestState = null, IDictionary<string, InputResponse> InputResponses = null, bool CanElicitUrl = false);
