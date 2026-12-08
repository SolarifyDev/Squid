using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Runbook;

[RequiresPermission(Permission.RunbookView)]
[MessageSummary("Get a Runbook in a project.")]
public class GetRunbookRequest : IRequest, ISpaceScoped
{
    [ResourceScopeExempt("The Runbook must belong to the scoped project and space; the handler verifies ownership.")]
    public int Id { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class GetRunbookResponse : SquidResponse<RunbookDto>
{
}
