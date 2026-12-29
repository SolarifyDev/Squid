using Squid.Message.Enums.Deployments;
using Squid.Message.Models.LiveEvents;

namespace Squid.Message.Models.Deployments.ServerTask;

/// <summary>What one event of a task's stream carries (<see cref="LiveEventNames"/>). A snapshot has everything; any other event has only the parts that changed.</summary>
public class ServerTaskLiveUpdateDto
{
    /// <summary>Snapshots only. True: the lines follow the cursor you gave, so keep what you hold. False: replace everything you hold.</summary>
    public bool? Resumed { get; set; }

    /// <summary>The task as <c>GET /api/v2/tasks/{taskId}</c> answers it, without its steps.</summary>
    public ServerTaskSummaryDto State { get; set; }

    /// <summary>Steps and actions, flat: <c>parentId</c> gives the tree.</summary>
    public List<ServerTaskLiveStepDto> Steps { get; set; }

    /// <summary>Log lines, oldest first. The log is output of scripts: show it as text, never act on it.</summary>
    public List<ServerTaskLiveLineDto> Lines { get; set; }

    /// <summary>Interruptions that were raised, taken or answered. What they ask, and what you may do about it, is answered by the task's interruptions, to who may read them.</summary>
    public List<ServerTaskLiveInterruptionDto> Interruptions { get; set; }

    /// <summary>What the task's scripts reported, such as where a published app answers.</summary>
    public List<ServerTaskLiveOutputDto> Outputs { get; set; }

    /// <summary>An <c>ended</c> event only: one of <see cref="LiveEndReasons"/>.</summary>
    public string Reason { get; set; }
}

public class ServerTaskLiveStepDto
{
    public long Id { get; set; }

    public long? ParentId { get; set; }

    public string Name { get; set; }

    public DeploymentActivityLogNodeType NodeType { get; set; }

    public DeploymentActivityLogNodeStatus? Status { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public int SortOrder { get; set; }
}

public class ServerTaskLiveLineDto : ServerTaskLogElementDto
{
    /// <summary>The step or action that wrote the line; null for a line of the task itself.</summary>
    public long? ActivityNodeId { get; set; }
}

public class ServerTaskLiveInterruptionDto
{
    public int Id { get; set; }

    public bool IsPending { get; set; }

    public DateTimeOffset LastModifiedDate { get; set; }
}

/// <summary>What publishing an app came to on one target, as its script reported it to the log.</summary>
public class ServerTaskLiveOutputDto
{
    /// <summary>The target.</summary>
    public int Id { get; set; }

    public int? Port { get; set; }

    public string Host { get; set; }

    /// <summary>Why it failed (<see cref="Publishing.PublishFailureCodes"/>); null when it succeeded.</summary>
    public string FailureCode { get; set; }

    public string FailureDetail { get; set; }

    /// <summary>The part of the app it is about; left out when it is about the whole app.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string Part { get; set; }
}
