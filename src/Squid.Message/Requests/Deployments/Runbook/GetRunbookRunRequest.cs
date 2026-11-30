using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Runbook;

// The read service checks RunbookView using persisted scope, not request fields.
public class GetRunbookRunRequest : IRequest
{
    public int RunId { get; set; }
}

public class GetRunbookRunResponse : SquidResponse<RunbookRunStatusDto>;

public class GetRunbookRunLogsRequest : IRequest
{
    public int RunId { get; set; }

    public long? AfterSequenceNumber { get; set; }

    public int? Take { get; set; }
}

public class GetRunbookRunLogsResponse : SquidResponse<ServerTaskLogPageDto>;
