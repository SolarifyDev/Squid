namespace Squid.Message.Enums.Plans;

/// <summary>The state of a <c>plan_approval</c> row. Persisted as <c>smallint</c>: never renumber.</summary>
public enum PlanApprovalStatus : short
{
    /// <summary>Recorded when an apply was refused for want of a person's confirmation; waits for that person.</summary>
    Pending = 1,

    /// <summary>The person approved it; the next first apply of the plan consumes it.</summary>
    Approved = 2,

    /// <summary>The person rejected it; the plan cannot be applied on this approval.</summary>
    Rejected = 3,

    /// <summary>An apply took the plan on this approval; it is never used for another first take.</summary>
    Consumed = 4
}
