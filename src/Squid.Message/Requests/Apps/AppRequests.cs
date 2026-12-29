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
