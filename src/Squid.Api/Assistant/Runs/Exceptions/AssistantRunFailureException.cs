using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>A run ends as Failed for a reason the run itself knows: <see cref="Kind"/> and the message are what the person sees, so neither may carry a key or anything a provider answered.</summary>
public abstract class AssistantRunFailureException(AssistantRunErrorKind kind, string message) : InvalidOperationException(message)
{
    public AssistantRunErrorKind Kind { get; } = kind;
}
