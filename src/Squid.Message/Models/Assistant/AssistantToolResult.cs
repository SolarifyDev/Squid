namespace Squid.Message.Models.Assistant;

/// <summary>What a tool answered: its text, whether it failed (a refusal of the user's permissions included), and its structured content as JSON when it has some.</summary>
public sealed record AssistantToolResult(string Text, bool IsError, string StructuredJson);
