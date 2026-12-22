using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Assistant;

/// <summary>Who a <c>ModelMessage</c> is from. A tool result is its own role because the two wire formats put it in different places (OpenAI: a message; Anthropic: a block of a user message).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ModelRole
{
    User = 0,
    Assistant = 1,
    ToolResult = 2
}
