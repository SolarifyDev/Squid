using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ServerTask;

/// <summary>
/// One page of a project's tasks, most recently queued first, optionally in one <see cref="State"/>, narrowed to the caller's scope. Like every
/// task message it is not bound to a space: <see cref="ProjectId"/> 0 lists the tasks that belong to no project (health checks, upgrades).
/// </summary>
[RequiresPermission(Permission.TaskView)]
[MessageSummary("List the tasks of a project.")]
public class ListServerTasksRequest : PagedRequest, IRequest
{
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public string State { get; set; }
}

public class ListServerTasksResponse : SquidResponse<PagedResult<ServerTaskSummaryDto>>
{
}
