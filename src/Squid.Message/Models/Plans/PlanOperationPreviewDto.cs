using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;

namespace Squid.Message.Models.Plans;

/// <summary>
/// The preview of one operation: what it does (<see cref="Summary"/>, the message's declared <see cref="Risk"/>), what it acts on
/// (<see cref="Targets"/>), the permissions it needs, whatever would refuse it (<see cref="Blockers"/>), the checks that wait for an earlier
/// result (<see cref="Deferred"/>) and, for an update or delete, the <see cref="Diff"/> against the resource as it is now. An operation with a
/// previewer of its own that passed the pipeline is <see cref="PreviewCompleteness.Rich"/>: its own read-only checks ran too, adding blockers and
/// <see cref="RiskReasons"/>, and <see cref="Rich"/> holds what they found (a deployment's preview); a previewer may also say it in <see cref="Details"/>,
/// lines a person reads (the confirmation shows them). Every other operation is <see cref="PreviewCompleteness.Generic"/>.
/// </summary>
public class PlanOperationPreviewDto
{
    public string Ref { get; set; }

    public string OperationId { get; set; }

    public string Message { get; set; }

    public string Summary { get; set; }

    public ChangeRisk? Risk { get; set; }

    public PlanOperationOutcome Outcome { get; set; }

    public List<PlanIssueDto> Blockers { get; set; } = [];

    public List<PlanIssueDto> Deferred { get; set; } = [];

    public List<PlanPermissionCheckDto> Permissions { get; set; } = [];

    public List<PlanTargetDto> Targets { get; set; } = [];

    public PlanDiffDto Diff { get; set; }

    public List<PlanRiskReasonDto> RiskReasons { get; set; } = [];

    public PreviewCompleteness Completeness { get; set; } = PreviewCompleteness.Generic;

    [NotLogged]
    public JsonElement? Rich { get; set; }

    /// <summary>What the operation will do, one line each, for a person to read before it is applied; empty when its previewer gives none.</summary>
    [NotLogged]
    public List<string> Details { get; set; } = [];
}
