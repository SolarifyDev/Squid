namespace Squid.Message.Models.Assistant;

/// <summary>One tool call the in-product assistant makes for a person: which user and space it acts in (always the server's own record, never what the model wrote in the arguments), which tool, and the arguments the model gave as a JSON object.</summary>
public sealed record AssistantToolCall(int UserId, int SpaceId, string ToolName, string ArgumentsJson);
