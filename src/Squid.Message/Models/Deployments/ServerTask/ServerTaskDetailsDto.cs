using System.Text.Json.Serialization;
using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.ServerTask;

public class ServerTaskSummaryDto
{
    public int Id { get; set; }

    public string Name { get; set; }

    public string Description { get; set; }

    public string State { get; set; }

    public DateTimeOffset QueueTime { get; set; }

    public DateTimeOffset? StartTime { get; set; }

    public DateTimeOffset? CompletedTime { get; set; }

    public DateTimeOffset LastModifiedDate { get; set; }

    public string ErrorMessage { get; set; }

    public bool HasWarningsOrErrors { get; set; }

    public bool HasPendingInterruptions { get; set; }

    public int? SpaceId { get; set; }

    public int ProjectId { get; set; }

    public int EnvironmentId { get; set; }

    public int DurationSeconds { get; set; }

    public bool IsCompleted { get; set; }

    /// <summary>
    /// True when the task was imported from Octopus: it is read-only history, so the UI stops polling and hides
    /// cancel / resume / interruption controls. Filled on the task-details read only; false elsewhere.
    /// </summary>
    public bool IsImported { get; set; }

    /// <summary>Every step that has started, in process order, with its status, times, targets and error. Filled on the single-task read only, and only once a step started; absent elsewhere.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ServerTaskStepStatusDto> Steps { get; set; }
}

public class ServerTaskProgressDto
{
    public int ProgressPercentage { get; set; }

    public string EstimatedTimeRemaining { get; set; }
}

public class ServerTaskLogElementDto
{
    public long Id { get; set; }

    public long SequenceNumber { get; set; }

    public ServerTaskLogCategory Category { get; set; }

    public string MessageText { get; set; }

    public string Detail { get; set; }

    public string Source { get; set; }

    public DateTimeOffset OccurredAt { get; set; }
}

public class ServerTaskActivityNodeDto
{
    public long Id { get; set; }

    public long? ParentId { get; set; }

    public string Name { get; set; }

    public DeploymentActivityLogNodeType NodeType { get; set; }

    public DeploymentActivityLogNodeStatus? Status { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public int SortOrder { get; set; }

    public List<ServerTaskLogElementDto> LogElements { get; set; } = [];

    public List<ServerTaskActivityNodeDto> Children { get; set; } = [];
}

public class ServerTaskDetailsDto
{
    public ServerTaskSummaryDto Task { get; set; }

    public List<ServerTaskActivityNodeDto> ActivityLogs { get; set; } = [];

    public long PhysicalLogSize { get; set; }

    public ServerTaskProgressDto Progress { get; set; } = new();

    /// <summary>
    /// The number of the task's last log line, read before the rest: to go on from this answer without missing a line, follow <c>GET /api/v2/tasks/{taskId}/events</c> with it as <c>after</c>. Absent until the task has logged a line.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LastSequenceNumber { get; set; }
}
