using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Import a validated Octopus import session into the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class ConfirmOctopusImportCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public Guid SessionId { get; set; }

    /// <summary>
    /// Queue the import as a background job and return the still-Validated session at once; the caller polls the
    /// session status. Off by default, so existing clients keep the synchronous confirmation.
    /// </summary>
    public bool RunInBackground { get; set; }
}

public class ConfirmOctopusImportResponse : SquidResponse<ConfirmOctopusImportResponseData>
{
}

public class ConfirmOctopusImportResponseData
{
    public OctopusImportSessionDto Session { get; set; }

    public OctopusImportBlockerSummaryDto BlockerSummary { get; set; }
}
