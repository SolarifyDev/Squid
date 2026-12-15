using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runs;

/// <summary>A run a worker took: <see cref="Attempt"/> is the fence every write of this worker names. A run taken over after its lease expired while Cancelling keeps that status.</summary>
public sealed record ClaimedRun(Guid RunId, Guid ConversationId, int Attempt, AssistantRunStatus Status);

/// <summary>Whose conversation a run belongs to: the user the tools run as and the space they run in.</summary>
public sealed record RunOwner(int UserId, int SpaceId, string Title);

/// <summary>How a run ended. <see cref="ErrorKind"/> and <see cref="ErrorMessage"/> are set only for <see cref="AssistantRunStatus.Failed"/>.</summary>
public sealed record RunOutcome(AssistantRunStatus Status, AssistantRunErrorKind? ErrorKind = null, string ErrorMessage = null);

/// <summary>An event to write, before it has a sequence number.</summary>
public sealed record RunEvent(string Kind, string PayloadJson);
