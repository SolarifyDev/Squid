using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

/// <summary>One page of the machine policies of the space the request names (every space's when it names none).</summary>
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("lists the machine policies of the space the request names")]
[MessageSummary("List the machine policies.")]
public class ListMachinePoliciesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListMachinePoliciesResponse : SquidResponse<PagedResult<MachinePolicyDto>>
{
}
