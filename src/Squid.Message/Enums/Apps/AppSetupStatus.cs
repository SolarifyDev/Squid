using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Apps;

/// <summary>Who has to act on a setup run. Stored by name in <c>app_setup_run.status</c>: never rename.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppSetupStatus
{
    /// <summary>Ready for any server.</summary>
    Queued = 0,

    /// <summary>One server works on it.</summary>
    Running = 1,

    /// <summary>Nobody works on it: it goes on when what it waits for has happened.</summary>
    Waiting = 2,

    Succeeded = 3,

    Failed = 4,

    Cancelled = 5
}
