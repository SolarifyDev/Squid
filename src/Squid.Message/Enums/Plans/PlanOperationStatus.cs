namespace Squid.Message.Enums.Plans;

/// <summary>What became of one operation when its plan was applied.</summary>
public enum PlanOperationStatus
{
    Applied = 1,

    Failed = 2,

    /// <summary>An earlier operation failed, so this one was not sent.</summary>
    NotRun = 3
}
