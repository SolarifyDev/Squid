namespace Squid.Message.Models.Events;

/// <summary>
/// Structured references of an AgentPlanApplied event: which plan was applied, how far it got, its risk, whether it required confirmation and
/// how the caller said it was confirmed, where the call came from, and each operation with what it does and what became of it.
/// </summary>
public sealed record PlanAppliedEventReferences
{
    public required string PlanId { get; init; }

    public required string Status { get; init; }

    public required string Risk { get; init; }

    public bool ConfirmationRequired { get; init; }

    public string ConfirmationMethod { get; init; }

    public required string Origin { get; init; }

    /// <summary>True when this apply resumed a plan already applied (in part or whole) under the same token.</summary>
    public bool Resumed { get; init; }

    /// <summary>True when this apply ran past its lock and another apply took the plan over to resume it; this one stopped, so the rest ran (or runs) there.</summary>
    public bool Superseded { get; init; }

    public IReadOnlyList<PlanAppliedOperationReference> Operations { get; init; } = [];
}

/// <summary>One operation of an applied plan, as the AgentPlanApplied event records it.</summary>
public sealed record PlanAppliedOperationReference(string Ref, string OperationId, string Summary, string Status);
