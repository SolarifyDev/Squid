using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Apps;

/// <summary>How far one item of a setup run is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppSetupItemState
{
    /// <summary>Its turn has not come.</summary>
    Pending = 0,

    /// <summary>Squid works on it.</summary>
    Active = 1,

    /// <summary>It goes on when a person does something; the item's actions say what.</summary>
    NeedsPerson = 2,

    Done = 3,

    Failed = 4,

    Cancelled = 5
}
