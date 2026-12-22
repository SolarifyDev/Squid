using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.ServerTask;

/// <summary>What a task did since a log cursor: its state now, the step it is on, and the log lines after the cursor.</summary>
public class ServerTaskProgressUpdateDto
{
    // The cursor and whether to go on come first: a client that cuts a long answer keeps them.

    /// <summary>The cursor for the next call: the last line's sequence number, or the cursor given when there were no new lines.</summary>
    public long? NextSequenceNumber { get; set; }

    /// <summary>More lines follow <see cref="NextSequenceNumber"/> than this answer carries.</summary>
    public bool HasMoreLines { get; set; }

    public bool IsCompleted { get; set; }

    public string State { get; set; }

    public int TaskId { get; set; }

    public bool HasPendingInterruptions { get; set; }

    /// <summary>The step running now, else the one that ran last; null before the first step starts or for a task without steps.</summary>
    public ServerTaskCurrentStepDto CurrentStep { get; set; }

    public ServerTaskProgressDto Progress { get; set; }

    /// <summary>Every step that has started, in process order, each with its status, times, targets and error; empty before the first step starts.</summary>
    public List<ServerTaskStepStatusDto> Steps { get; set; } = [];

    /// <summary>How many of the earliest finished steps were left out of <see cref="Steps"/> so the answer stays whole (a very long process).</summary>
    public int EarlierStepsOmitted { get; set; }

    /// <summary>The lines after the cursor, bounded by count and by characters; a single line too long for one answer is cut and marked.</summary>
    public List<ServerTaskLogElementDto> NewLines { get; set; } = [];
}

/// <summary>A step of a task's activity: <see cref="Index"/> is its order in the deployment process (1-based).</summary>
public class ServerTaskCurrentStepDto
{
    public string Name { get; set; }

    public int Index { get; set; }

    public DeploymentActivityLogNodeStatus? Status { get; set; }
}
