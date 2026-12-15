namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The run does not exist in the caller's conversation. Mapped to 404.</summary>
public sealed class AssistantRunNotFoundException(Guid runId) : InvalidOperationException($"Assistant run {runId} was not found")
{
    public const string ErrorKind = "AssistantRunNotFound";

    public Guid RunId { get; } = runId;
}
