using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Assistant;

/// <summary>How an optional setting of the assistant is entered.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssistantModelOptionKind
{
    Integer = 0,
    JsonObject = 1,
    Boolean = 2
}
