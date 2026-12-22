using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Upload an Octopus export file to start an import session.")]
[NotPlannable("its body is an uploaded export file, which a plan cannot hash and send again")]
[ChangeRisk(ChangeRisk.Medium)]
public class UploadOctopusImportCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [SecretField] public string Password { get; set; }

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
