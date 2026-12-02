using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

/// <summary>One page of the machine policies, every space's: a policy stays listed to and assignable from every space, as the legacy list has it.</summary>
[RequiresPermission(Permission.MachineView)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("List the machine policies.")]
public class ListMachinePoliciesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListMachinePoliciesResponse : SquidResponse<PagedResult<MachinePolicyDto>>
{
}
