using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Response;

namespace Squid.Message.Requests.Apps;

/// <summary>For whoever may open the app; a run that has no app yet, for whoever started it.</summary>
[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[MessageSummary("Get one run that publishes an app: how far it is, or how it ended.")]
public class GetAppSetupRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.AppSetup)]
    public int SetupId { get; set; }
}

public class GetAppSetupResponse : SquidResponse<AppSetupDto>
{
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the runs that publish apps, newest first.")]
public class ListAppSetupsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>Only the runs of this app.</summary>
    [ResourceScopeExempt("list filter criteria; results are narrowed to the caller's scope by the list query")]
    public int? ProjectId { get; set; }

    /// <summary>Only the runs that are not over.</summary>
    public bool OpenOnly { get; set; }
}

public class ListAppSetupsResponse : SquidResponse<PagedResult<AppSetupDto>>
{
}
