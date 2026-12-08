using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Interruption;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Interruption;

/// <summary>One page of a task's pending interruptions in the request space, oldest first, each with what the caller may do about it.</summary>
[RequiresPermission(Permission.InterruptionView)]
[MessageSummary("List the pending interruptions of a task.")]
public class ListTaskInterruptionsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class ListTaskInterruptionsResponse : SquidResponse<PagedResult<InterruptionDto>>
{
}
