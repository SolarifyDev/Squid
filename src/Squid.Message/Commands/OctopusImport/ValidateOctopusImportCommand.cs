using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Validate an Octopus import session's plan before importing.")]
[ChangeRisk(ChangeRisk.Medium)]
public class ValidateOctopusImportCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public Guid SessionId { get; set; }

    public OctopusImportPreviewPlanDto PreviewPlan { get; set; }
}

public class ValidateOctopusImportResponse : SquidResponse<ValidateOctopusImportResponseData>
{
}

public class ValidateOctopusImportResponseData
{
    public OctopusImportSessionDto Session { get; set; }

    public OctopusImportPreviewPlanDto PreviewPlan { get; set; }

    public OctopusImportValidationResultDto Validation { get; set; }

    public OctopusImportBlockerSummaryDto BlockerSummary { get; set; }
}
