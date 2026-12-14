using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Runbook;

[RequiresPermission(Permission.RunbookRun)]
[MessageSummary("List the environments where a Runbook can run.")]
public class GetRunbookEligibleEnvironmentsRequest : IRequest, ISpaceScoped
{
    [ResourceScope(ResourceKind.Runbook)]
    public int Id { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class GetRunbookEligibleEnvironmentsResponse
    : SquidResponse<GetRunbookEligibleEnvironmentsResponseData>
{
}

public class GetRunbookEligibleEnvironmentsResponseData
{
    public List<EnvironmentDto> Environments { get; set; } = new();
}
