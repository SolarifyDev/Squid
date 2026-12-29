using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Machines;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

[RequiresPermission(Permission.MachineView)]
[MessageSummary("Say whether the apps of a server get https addresses, and why not.")]
public class GetServerHttpsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Machine)]
    public int MachineId { get; set; }
}

public class GetServerHttpsResponse : SquidResponse<ServerHttpsDto>
{
}
