using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("List the machine policies.")]
public class GetMachinePoliciesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetMachinePoliciesResponse : SquidResponse<GetMachinePoliciesResponseData>
{
}

public class GetMachinePoliciesResponseData
{
    public List<MachinePolicyDto> MachinePolicies { get; set; }
}
