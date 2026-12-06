using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ServerTask;

[RequiresPermission(Permission.TaskView)]
[MessageSummary("Get a task.")]
public class GetServerTaskRequest : IRequest
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class GetServerTaskResponse : SquidResponse<ServerTaskSummaryDto>;

[RequiresPermission(Permission.TaskView)]
[MessageSummary("Get a task with its activity tree and logs.")]
public class GetServerTaskDetailsRequest : IRequest
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }

    public bool? Verbose { get; set; }

    public int? Tail { get; set; }
}

public class GetServerTaskDetailsResponse : SquidResponse<ServerTaskDetailsDto>;

[RequiresPermission(Permission.TaskView)]
[MessageSummary("Get a page of a task's log.")]
public class GetServerTaskLogsRequest : IRequest
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }

    public long? AfterSequenceNumber { get; set; }

    public int? Take { get; set; }
}

public class GetServerTaskLogsResponse : SquidResponse<ServerTaskLogPageDto>;

[RequiresPermission(Permission.TaskView)]
[MessageSummary("Get a page of the log of one step of a task.")]
public class GetServerTaskNodeLogsRequest : IRequest
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }

    public long NodeId { get; set; }

    public long? AfterSequenceNumber { get; set; }

    public int? Take { get; set; }
}

public class GetServerTaskNodeLogsResponse : SquidResponse<ServerTaskLogPageDto>;
