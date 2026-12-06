namespace Squid.Message.Enums.Plans;

/// <summary>What a preview found for one operation of a plan.</summary>
public enum PlanOperationOutcome
{
    /// <summary>Every check the pipeline runs before the handler passed.</summary>
    Ready = 1,

    /// <summary>A check failed; the operation would be refused as it stands. A plan with a blocked operation gets no token.</summary>
    Blocked = 2,

    /// <summary>Nothing failed, but some checks wait for the result of an earlier operation and run when the plan is applied.</summary>
    Deferred = 3
}
