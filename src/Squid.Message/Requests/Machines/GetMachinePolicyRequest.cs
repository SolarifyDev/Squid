using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("Get a machine policy.")]
public class GetMachinePolicyRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int Id { get; set; }
}

public class GetMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
