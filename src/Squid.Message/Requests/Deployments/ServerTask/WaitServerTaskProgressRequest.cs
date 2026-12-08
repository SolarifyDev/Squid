using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ServerTask;

/// <summary>
/// A bounded long poll of one task: answers as soon as the task has log lines after <see cref="AfterSequenceNumber"/> (from the start when
/// absent), has finished, or its state changed while waiting; otherwise after <see cref="WaitSeconds"/>. Stateless: the cursor is the caller's.
/// </summary>
[RequiresPermission(Permission.TaskView)]
[MessageSummary("Wait for a task's next log lines or state change, then get its state, step and new lines.")]
public class WaitServerTaskProgressRequest : IRequest
{
    public const int DefaultWaitSeconds = 20;

    public const int MinWaitSeconds = 1;

    public const int MaxWaitSeconds = 25;

    public const int DefaultTake = 200;

    public const int MaxTake = 500;

    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }

    /// <summary>The last sequence number already read (the previous answer's <c>nextSequenceNumber</c>); absent: from the start of the log.</summary>
    public long? AfterSequenceNumber { get; set; }

    /// <summary>The longest wait, in seconds (1–25).</summary>
    public int WaitSeconds { get; set; } = DefaultWaitSeconds;

    /// <summary>The most new lines one answer carries (1–500, default 200); the rest come on the next call.</summary>
    public int? Take { get; set; }
}

public class WaitServerTaskProgressResponse : SquidResponse<ServerTaskProgressUpdateDto>;
