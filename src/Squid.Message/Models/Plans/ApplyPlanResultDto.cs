using Squid.Message.Enums.Plans;

namespace Squid.Message.Models.Plans;

/// <summary>What applying a plan did: whether every operation ran (<see cref="Status"/>) and, per operation in plan order, its result.</summary>
public class ApplyPlanResultDto
{
    public string PlanId { get; set; }

    public PlanApplyStatus Status { get; set; }

    public List<PlanOperationResultDto> Operations { get; set; } = [];
}

/// <summary>
/// One operation of an applied plan. <see cref="Data"/> is what the operation answered (its response's data) when it was applied; a later
/// operation's reference points into it. <see cref="Errors"/> say why it failed, under the stable codes of a preview. An operation after the
/// failed one did not run.
/// </summary>
public class PlanOperationResultDto
{
    public string Ref { get; set; }

    public string OperationId { get; set; }

    public PlanOperationStatus Status { get; set; }

    /// <summary>Typed as object so it is written as the operation's own data type: a stored copy (an idempotent replay) leaves out its secret fields, as it would for the operation called directly.</summary>
    public object Data { get; set; }

    public List<PlanIssueDto> Errors { get; set; } = [];
}
