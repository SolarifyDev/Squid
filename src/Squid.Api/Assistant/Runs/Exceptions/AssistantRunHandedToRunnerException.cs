namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The server's worker settled the approval a run of a person's own computer waited for, and the same transaction put the run back in the queue for that computer: it is not an ending, and this worker writes nothing more.</summary>
public sealed class AssistantRunHandedToRunnerException(Guid runId) : InvalidOperationException($"Assistant run {runId} was settled and handed back to its computer")
{
    public Guid RunId { get; } = runId;
}
