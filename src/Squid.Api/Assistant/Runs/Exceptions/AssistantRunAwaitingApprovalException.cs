namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The run stopped to wait for a person's approval and has already written that (status, awaiting state, events, no lease): it is not an ending, and this worker writes nothing more.</summary>
public sealed class AssistantRunAwaitingApprovalException(string planId) : InvalidOperationException($"The run is waiting for the approval of plan {planId}")
{
    public string PlanId { get; } = planId;
}
