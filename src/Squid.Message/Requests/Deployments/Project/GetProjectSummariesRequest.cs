using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

[RequiresPermission(Permission.ProjectView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("Get deployment summaries of projects per environment.")]
public class GetProjectSummariesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScopeExempt("list filter criteria; results are narrowed to the caller's scope by the list query")]
    public List<int> ProjectGroupIds { get; set; }
    [ResourceScopeExempt("list filter criteria; results are narrowed to the caller's scope by the list query")]
    public List<int> ProjectIds { get; set; }
    [ResourceScopeExempt("list filter criteria; results are narrowed to the caller's scope by the list query")]
    public List<int> EnvironmentIds { get; set; }
}

public class GetProjectSummariesResponse : SquidResponse<GetProjectSummariesResponseData>
{
}

public class GetProjectSummariesResponseData
{
    public List<ProjectGroupSummaryDto> Groups { get; set; }
    public List<ProjectDashboardEnvironmentDto> Environments { get; set; }
    public List<ProjectDashboardItemDto> Items { get; set; }
}
