using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Assistant;

/// <summary>Where an assistant run is. Stored by name in <c>assistant_run.status</c>: the names are persisted, never rename. A run in <see cref="Queued"/>, <see cref="Running"/>, <see cref="Cancelling"/> or <see cref="AwaitingApproval"/> is active; an awaiting run holds no worker until a person's decision (or the approval's expiry) queues it again.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssistantRunStatus
{
    Queued = 0,
    Running = 1,
    Cancelling = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5,
    AwaitingApproval = 6
}
