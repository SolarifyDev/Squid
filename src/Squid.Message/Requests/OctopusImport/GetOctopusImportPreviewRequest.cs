using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Requests.OctopusImport;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Preview what an Octopus import session would import.")]
[ChangesState("records the preview on the import session")]
public class GetOctopusImportPreviewRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public Guid SessionId { get; set; }
}

public class GetOctopusImportPreviewResponse : SquidResponse<GetOctopusImportPreviewResponseData>
{
}

public class GetOctopusImportPreviewResponseData
{
    public OctopusImportSessionDto Session { get; set; }

    public OctopusImportPreviewPlanDto PreviewPlan { get; set; }

    public OctopusImportBlockerSummaryDto BlockerSummary { get; set; }
}
