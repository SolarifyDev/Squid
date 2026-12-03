namespace Squid.Message.Enums.Plans;

/// <summary>How far applying a plan got. Nothing is undone after a failure: the operations applied before it stay applied.</summary>
public enum PlanApplyStatus
{
    /// <summary>Every operation was applied.</summary>
    Applied = 1,

    /// <summary>Some operations were applied, then one failed and the rest did not run.</summary>
    PartiallyApplied = 2,

    /// <summary>The first operation failed; nothing was applied.</summary>
    Failed = 3,

    /// <summary>The apply call was cancelled while its operations ran; those that ran stay applied. Applying the same plan again resumes it.</summary>
    Interrupted = 4
}
