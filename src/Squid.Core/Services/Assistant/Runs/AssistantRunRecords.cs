using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runs;

/// <summary>A run a worker took: <see cref="Attempt"/> is the fence every write of this worker names. A run taken over after its lease expired while Cancelling keeps that status.</summary>
public sealed record ClaimedRun(Guid RunId, Guid ConversationId, int Attempt, AssistantRunStatus Status)
{
    /// <summary>What the run was waiting for when it was claimed (a person's decision or the approval's expiry); null for a run that was not waiting.</summary>
    public AwaitingApproval Awaiting { get; init; }
}

/// <summary>The apply a paused run is waiting to make: the plan, the tool call that asked and its exact arguments (what the model sent), and when the approval expires.</summary>
public sealed record AwaitingApproval(string PlanId, string ToolCallId, string ArgumentsJson, DateTimeOffset Until);

/// <summary>What a run writes in the one transaction that pauses it: the turn so far (the assistant message and the tool messages that answer its calls), what the turn cost, the apply it waits for and the events that say so.</summary>
public sealed record RunPause(IReadOnlyList<ModelMessage> Messages, ModelUsage Usage, AwaitingApproval Awaiting, IReadOnlyList<RunEvent> Events);

/// <summary>What a run writes when the approval it waited for has been answered: the real result that replaces the tool message that said it was waiting, and the events that say so. The awaiting state is cleared in the same transaction.</summary>
public sealed record RunResolution(ModelMessage Replacement, IReadOnlyList<RunEvent> Events);

/// <summary>Whose conversation a run belongs to: the user the tools run as and the space they run in.</summary>
public sealed record RunOwner(int UserId, int SpaceId, string Title);

/// <summary>How a run ended. <see cref="ErrorKind"/> and <see cref="ErrorMessage"/> are set only for <see cref="AssistantRunStatus.Failed"/>.</summary>
public sealed record RunOutcome(AssistantRunStatus Status, AssistantRunErrorKind? ErrorKind = null, string ErrorMessage = null);

/// <summary>An event to write, before it has a sequence number.</summary>
public sealed record RunEvent(string Kind, string PayloadJson);
