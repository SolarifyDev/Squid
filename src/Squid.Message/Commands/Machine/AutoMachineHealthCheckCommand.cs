using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("acts on every machine of the space")]
[MessageSummary("Run a health check on every machine in the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class AutoMachineHealthCheckCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class AutoMachineHealthCheckResponse : SquidResponse
{
}
