using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Requests.OctopusImport;

/// <summary>The Octopus projects a session's source holds, with the session's current selection.</summary>
[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("List the Octopus projects of an import session and the current selection.")]
public class GetOctopusImportProjectsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public Guid SessionId { get; set; }
}

public class GetOctopusImportProjectsResponse : SquidResponse<OctopusImportProjectListDto>
{
}
