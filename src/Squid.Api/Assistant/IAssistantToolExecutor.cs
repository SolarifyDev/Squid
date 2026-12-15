using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant;

/// <summary>
/// Runs one tool call of the in-product assistant as the user it is for, never as the server: the loop that calls it runs outside the user's
/// request (in the background, on any pod), where a plain scope would resolve the internal user and skip authorization. The tool is one of the
/// MCP tools (<see cref="AssistantToolAllowlist"/>: the read-only ones and the apply of a plan), run through the same invoker and pipeline as over MCP.
/// A refusal of the call itself (an unknown or not allowed tool, a user who cannot be acted as) is an exception; whatever the tool answers, a
/// refusal of the user's permissions included, is a result.
/// </summary>
public interface IAssistantToolExecutor
{
    Task<AssistantToolResult> ExecuteAsync(AssistantToolCall call, CancellationToken ct);
}
