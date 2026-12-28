namespace Squid.Message.Models.Assistant;

/// <summary>The kinds of event a run writes to <c>assistant_event</c>, in the order a client sees them. The values are on the wire: never change one.</summary>
public static class AssistantEventKinds
{
    /// <summary>The run started on a worker (payload: <c>attempt</c>).</summary>
    public const string RunStarted = "run.started";

    /// <summary>A worker took over a run its first worker lost: text streamed since the last <see cref="TurnCompleted"/> belongs to a turn that starts again (payload: <c>attempt</c>).</summary>
    public const string RunResumed = "run.resumed";

    /// <summary>A model call failed in a way worth trying again and will be, after a wait (payload: <c>attempt</c>: which retry it is, from 1; <c>maxAttempts</c>: how many retries there are (5), for "attempt 2 of 5"; <c>waitSeconds</c>; <c>reason</c>: <c>rate_limited</c>, <c>server_error</c>, <c>unreachable</c>, <c>connection_lost</c>, <c>stream_ended_early</c>, <c>request_timeout</c> or <c>conflict</c>). When text of the turn had already been shown, a <see cref="RunResumed"/> follows at once: the turn starts again.</summary>
    public const string ModelRetrying = "model.retrying";

    public const string TextDelta = "text.delta";

    /// <summary>A tool call started (payload: <c>id</c>, <c>name</c>; <c>taskId</c> when it waits for a task, which the page then follows live itself).</summary>
    public const string ToolStarted = "tool.started";

    public const string ToolFinished = "tool.finished";

    /// <summary>A turn's messages were saved (payload: <c>turn</c>).</summary>
    public const string TurnCompleted = "turn.completed";

    /// <summary>The run stopped to wait for a person to approve the plan it asked to apply (payload: <c>planId</c>, <c>toolCallId</c>, <c>expiresAt</c>, <c>confirmation</c>: the summary the server built, never the model's words).</summary>
    public const string ApprovalRequested = "approval.requested";

    /// <summary>A run that waited for an approval was taken up again, and how it went (payload: <c>planId</c>, <c>outcome</c>: <c>approved</c>, <c>rejected</c> or <c>expired</c>).</summary>
    public const string ApprovalDecided = "approval.decided";

    /// <summary>The run failed (payload: <c>kind</c>, <c>message</c>); <see cref="RunFinished"/> follows.</summary>
    public const string RunFailed = "run.failed";

    /// <summary>The last event of every run (payload: <c>status</c>, <c>inputTokens</c>, <c>outputTokens</c>).</summary>
    public const string RunFinished = "run.finished";
}
