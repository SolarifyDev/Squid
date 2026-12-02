using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Requests.Machines;

/// <summary>One machine of the request space; a machine of another space, or none, is not found.</summary>
[RequiresPermission(Permission.MachineView)]
[MessageSummary("Get a machine of the current space.")]
public class GetMachineRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Machine)]
    public int Id { get; set; }
}

public class GetMachineResponse : SquidResponse<MachineDto>
{
}
