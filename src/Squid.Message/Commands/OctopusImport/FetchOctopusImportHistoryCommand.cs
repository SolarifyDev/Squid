using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

/// <summary>Fetches the next chunk of deployment history from an Octopus server into an Uploaded session.</summary>
[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Fetch the next chunk of deployment history from an Octopus server into an import session.")]
[ChangeRisk(ChangeRisk.Medium)]
public class FetchOctopusImportHistoryCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public Guid SessionId { get; set; }

    public string ServerUrl { get; set; }

    [SecretField] public string ApiKey { get; set; }

    public string OctopusSpaceId { get; set; }
}

public class FetchOctopusImportHistoryResponse : SquidResponse<OctopusHistoryFetchProgressDto>
{
}
