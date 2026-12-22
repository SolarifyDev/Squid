using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The assistant was switched off, or the space no longer allows AI agents, between the message and the run.</summary>
public sealed class AssistantRunUnavailableException(string reason) : AssistantRunFailureException(AssistantRunErrorKind.AssistantDisabled, $"The assistant is not available: {reason}.");
