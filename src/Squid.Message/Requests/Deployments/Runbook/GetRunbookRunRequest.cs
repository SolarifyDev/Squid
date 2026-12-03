using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Runbook;

[RequiresPermission(Permission.RunbookView)]
public class GetRunbookRunsRequest : IPaginatedRequest, ISpaceScoped
{
    [ResourceScopeExempt("The handler verifies Runbook ownership in the requested project and space.")]
    public int Id { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public int PageIndex { get; set; }
    public int PageSize { get; set; }
}

public class GetRunbookRunsResponse : SquidResponse<GetRunbookRunsResponseData>;

public class GetRunbookRunsResponseData
{
    public int Count { get; set; }
    public List<RunbookRunStatusDto> Runs { get; set; } = [];
}

public interface IRunbookRunReadRequest : ISpaceScoped
{
    int RunId { get; }
}

[RequiresPermission(Permission.RunbookView)]
public class GetRunbookRunRequest : IRequest, IRunbookRunReadRequest
{
    [ResourceScope(ResourceKind.RunbookRun)]
    public int RunId { get; set; }

    public int? SpaceId { get; set; }
}

public class GetRunbookRunResponse : SquidResponse<RunbookRunStatusDto>;

[RequiresPermission(Permission.RunbookView)]
public class GetRunbookRunLogsRequest : IRequest, IRunbookRunReadRequest
{
    [ResourceScope(ResourceKind.RunbookRun)]
    public int RunId { get; set; }

    public int? SpaceId { get; set; }

    public long? AfterSequenceNumber { get; set; }

    public int? Take { get; set; }
}

public class GetRunbookRunLogsResponse : SquidResponse<ServerTaskLogPageDto>;
