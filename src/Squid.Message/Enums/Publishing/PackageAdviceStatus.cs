using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Publishing;

/// <summary>How far a question about a package is. Stored by name in <c>package_advice.status</c>: never rename.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PackageAdviceStatus
{
    /// <summary>Ready for any server.</summary>
    Waiting = 0,

    /// <summary>One server asks the model.</summary>
    Running = 1,

    /// <summary>Answered. No proposals means there is nothing to suggest.</summary>
    Done = 2,

    Failed = 3
}
