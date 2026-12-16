using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>A limit of the settings ended the run: its model calls, its output tokens for one answer, or its time.</summary>
public sealed class AssistantRunLimitReachedException(string limit) : AssistantRunFailureException(AssistantRunErrorKind.LimitReached, $"The assistant stopped because it reached its limit of {limit}.");
