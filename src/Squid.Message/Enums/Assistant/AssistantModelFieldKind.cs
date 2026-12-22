using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Assistant;

/// <summary>How a setting of a wire format is entered. <see cref="Secret"/> values are encrypted at rest and never returned.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssistantModelFieldKind
{
    Text = 0,
    Secret = 1
}
