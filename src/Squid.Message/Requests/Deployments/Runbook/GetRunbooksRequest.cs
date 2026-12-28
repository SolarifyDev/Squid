using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Runbook;

[RequiresPermission(Permission.RunbookView)]
[MessageSummary("List the Runbooks in a project.")]
public class GetRunbooksRequest : IPaginatedRequest, ISpaceScoped
{
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }

    public int PageIndex { get; set; }

    public int PageSize { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class GetRunbooksResponse : SquidResponse<PagedResult<RunbookDto>>
{
}

public class GetRunbooksResponseData
{
    public int Count { get; set; }

    public List<RunbookDto> Runbooks { get; set; } = new();
}
