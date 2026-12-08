using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("looked up by agent subscription id, which names no machine id")]
[MessageSummary("Check whether a polling agent is connected.")]
public class GetConnectionStatusRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public string SubscriptionId { get; set; }
}

public class GetConnectionStatusResponse : SquidResponse<GetConnectionStatusResponseData>
{
}

public class GetConnectionStatusResponseData
{
    public bool Connected { get; set; }
}
