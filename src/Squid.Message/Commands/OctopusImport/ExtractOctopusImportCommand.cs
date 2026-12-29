using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Read the uploaded Octopus export of an import session.")]
[ChangeRisk(ChangeRisk.Medium)]
public class ExtractOctopusImportCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public Guid SessionId { get; set; }
}

public class ExtractOctopusImportResponse : SquidResponse<ExtractOctopusImportResponseData>
{
}

public class ExtractOctopusImportResponseData
{
    public OctopusImportSessionDto Session { get; set; }

    public OctopusImportExtractionResultDto Extraction { get; set; }

    public OctopusImportBlockerSummaryDto BlockerSummary { get; set; }
}
