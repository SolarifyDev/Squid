using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Interruption;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Interruption;

[RequiresPermission(Permission.InterruptionView)]
[MessageSummary("List the pending interruptions of a task.")]
public class GetPendingInterruptionsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.ServerTask)]
    public int ServerTaskId { get; set; }
}

public class GetPendingInterruptionsResponse : SquidResponse
{
    public List<InterruptionDto> Interruptions { get; set; } = new();
}
