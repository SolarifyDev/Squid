using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.ServerTask;

/// <summary>
/// One step of a task's run as its activity tree records it: its order in the deployment process (<see cref="Index"/>, 1-based), status, when
/// it started and ended, the targets it ran on, and, for a step that failed, the last error it logged. A step that has not started yet is not listed.
/// </summary>
public class ServerTaskStepStatusDto
{
    /// <summary>The most target names a step lists; <see cref="TargetCount"/> counts them all.</summary>
    public const int MaxTargetNames = 10;

    /// <summary>The longest <see cref="Error"/>, in characters; a longer error is cut and ends with an ellipsis.</summary>
    public const int MaxErrorLength = 300;

    public int Index { get; set; }

    public string Name { get; set; }

    public DeploymentActivityLogNodeStatus? Status { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>The targets the step ran on, in the order they started (at most <see cref="MaxTargetNames"/>); empty for a step that ran on the server.</summary>
    public List<string> Targets { get; set; } = [];

    public int TargetCount { get; set; }

    /// <summary>The last error line the step or one of its targets logged, when the step failed; null otherwise.</summary>
    public string Error { get; set; }
}
