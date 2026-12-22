namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>This worker no longer holds the run (another took it over after the lease expired, or it already ended): it writes nothing more, since whatever it writes is no longer its to write.</summary>
public sealed class AssistantRunLostException(Guid runId) : InvalidOperationException($"Assistant run {runId} is no longer held by this worker")
{
    public Guid RunId { get; } = runId;
}
