using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Plans;

/// <summary>
/// What a person confirms before a plan that requires confirmation is applied: the plan's id (sent back as the apply's <c>confirmedPlanId</c>),
/// its risk, when it expires and, in order, what each operation does.
/// </summary>
public class PlanConfirmationDto
{
    public string PlanId { get; set; }

    public ChangeRisk Risk { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The plan holds a decision only a person can take: a <c>confirmedPlanId</c> does not count, only an approval of this plan in Squid itself. After it, the same apply is sent again.</summary>
    public bool OnlyInSquid { get; set; }

    public List<PlanOperationSummaryDto> Operations { get; set; } = [];
}

/// <summary>
/// One operation of a plan to confirm, as the server sees it when the apply asks for confirmation (never as the client describes it): its ref,
/// operation id, what sending it does, its declared risk and why it weighs more (each protected environment it touches), the existing resources
/// it names (where they sit), what its previewer says it will do and, for an update or delete, what it changes in the resource as it is now (secret fields only shown as set).
/// </summary>
public class PlanOperationSummaryDto
{
    public string Ref { get; set; }

    public string OperationId { get; set; }

    public string Summary { get; set; }

    public ChangeRisk? Risk { get; set; }

    /// <summary>Why the operation weighs more than its declared risk, such as each protected environment it touches.</summary>
    public List<PlanRiskReasonDto> RiskReasons { get; set; } = [];

    public List<PlanTargetDto> Targets { get; set; } = [];

    public PlanDiffDto Diff { get; set; }

    /// <summary>What the operation will do, one line each, as its previewer describes it to a person (what a publish creates); empty when it gives none.</summary>
    [NotLogged]
    public List<string> Details { get; set; } = [];
}
