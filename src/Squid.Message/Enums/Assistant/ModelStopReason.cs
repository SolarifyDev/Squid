using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Assistant;

/// <summary>Why a model turn ended, the same whichever wire format carried it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ModelStopReason
{
    EndTurn = 0,
    ToolUse = 1,
    MaxTokens = 2,
    Other = 3
}
