using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes")]
[MessageSummary("Upload an Octopus export file to start an import session.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UploadOctopusImportCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public string Password { get; set; }

    public string FileName { get; set; }

    public string ContentType { get; set; }

    public long SizeBytes { get; set; }

    public Stream Content { get; set; }
}

public class UploadOctopusImportResponse : SquidResponse<UploadOctopusImportResponseData>
{
}

public class UploadOctopusImportResponseData
{
    public OctopusImportSessionDto Session { get; set; }

    public OctopusImportBlockerSummaryDto BlockerSummary { get; set; }
}
