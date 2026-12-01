using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ServerTask;

/// <summary>One task's summary; a missing task is not found.</summary>
[RequiresPermission(Permission.TaskView)]
public class GetServerTaskSummaryRequest : IRequest
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class GetServerTaskSummaryResponse : SquidResponse<ServerTaskSummaryDto>
{
}
