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

    /// <summary>How many lines an <see cref="UntilDone"/> answer carries when <see cref="Take"/> is not given: the end of the log, not the whole of it.</summary>
    public const int DefaultUntilDoneTake = 30;

    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }

    /// <summary>The last sequence number already read (the previous answer's <c>nextSequenceNumber</c>); absent: from the start of the log.</summary>
    public long? AfterSequenceNumber { get; set; }

    /// <summary>The longest wait, in seconds (1–25).</summary>
    public int WaitSeconds { get; set; } = DefaultWaitSeconds;

    /// <summary>The most new lines one answer carries (1–500, default 200); the rest come on the next call.</summary>
    public int? Take { get; set; }

    /// <summary>
    /// Wait until the task has finished or needs a person (an interruption to answer, or paused), not until the next log line: answers with the task's final state, its steps and only the last lines (<see cref="Take"/>, default 30),
    /// never the whole log. For the in-product assistant, which has no HTTP time limit, the wait lasts as long as the task needs (up to 30 minutes, ended at once when its run is cancelled); for any other caller it is still at most
    /// <see cref="WaitSeconds"/>, and an answer that is not completed and needs nobody is followed by the same call again. Absent or false: the call as it always was.
    /// </summary>
    public bool UntilDone { get; set; }
}

public class WaitServerTaskProgressResponse : SquidResponse<ServerTaskProgressUpdateDto>;
