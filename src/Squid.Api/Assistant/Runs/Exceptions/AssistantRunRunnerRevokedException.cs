using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The computer a conversation runs on was removed (or is not its owner's): the run ends Failed with <c>RunnerRevoked</c>.</summary>
public sealed class AssistantRunRunnerRevokedException() : AssistantRunFailureException(AssistantRunErrorKind.RunnerRevoked, "The computer this conversation runs on was removed in Squid.");
