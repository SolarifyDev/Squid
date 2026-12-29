using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Response;

namespace Squid.Message.Requests.Apps;

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List published apps with their status, address and version.")]
public class GetAppsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetAppsResponse : SquidResponse<PagedResult<AppDto>>
{
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[MessageSummary("Get one published app with its versions and settings.")]
public class GetAppRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetAppResponse : SquidResponse<AppDetailDto>
{
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.ProcessView)]
[MessageSummary("Tell whether the steps of a published app are still as Squid made them.")]
public class GetAppStepsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetAppStepsResponse : SquidResponse<AppStepsDto>
{
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[MessageSummary("List the files Squid keeps for a published app, by server.")]
public class GetAppKeptFilesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetAppKeptFilesResponse : SquidResponse<List<AppKeptFilesDto>>
{
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[MessageSummary("List the databases Squid made for a published app, with their backups.")]
public class GetAppDatabasesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetAppDatabasesResponse : SquidResponse<List<AppDatabaseDto>>
{
}

/// <summary>Asks the server, so it takes a moment, and longer while a deployment runs there.</summary>
[RequiresPermission(Permission.ProjectDelete)]
[MessageSummary("Look on the server how large kept files of an app are and which container has them.")]
public class GetAppKeptFilesStateRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the kept files of the app")]
    public int KeptFilesId { get; set; }
}

public class GetAppKeptFilesStateResponse : SquidResponse<AppKeptFilesStateDto>
{
}

/// <summary>An app that was deleted leaves its files on the server. Only who sees every project of the space sees them: nobody else can be asked about a project that is gone.</summary>
[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; empty for a caller whose scope hides any project")]
[MessageSummary("List the files Squid still keeps on servers for apps that were deleted.")]
public class GetKeptFilesOfDeletedAppsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetKeptFilesOfDeletedAppsResponse : SquidResponse<PagedResult<AppKeptFilesDto>>
{
}

/// <summary>An app that was deleted leaves its database on the server. Only who sees every project of the space sees them, as for the files.</summary>
[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.DeploymentView)]
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; empty for a caller whose scope hides any project")]
[MessageSummary("List the databases Squid still has on servers for apps that were deleted.")]
public class GetDatabasesOfDeletedAppsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetDatabasesOfDeletedAppsResponse : SquidResponse<PagedResult<AppDatabaseDto>>
{
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.VariableView)]
[MessageSummary("List the variables a published app runs with, without the values of secrets.")]
public class GetAppVariablesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetAppVariablesResponse : SquidResponse<AppVariablesDto>
{
}

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the servers an app can run on, and why some cannot be chosen now.")]
public class GetAppServersRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetAppServersResponse : SquidResponse<PagedResult<AppServerDto>>
{
}
