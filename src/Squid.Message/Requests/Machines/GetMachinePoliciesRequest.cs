using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("lists the machine policies of the space the request names")]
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
