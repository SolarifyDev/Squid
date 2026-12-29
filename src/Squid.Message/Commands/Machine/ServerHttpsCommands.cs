using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Machines;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>
/// Starts a web server on a server that gives its apps https addresses under a domain. It takes ports 80 and 443, only when both are free, and stays only when a test certificate shows that the server can be reached
/// from the internet by that name. Answers at once; <c>GET /v2/machines/{machineId}/https</c> says how it went. For the same domain it can be asked again, which starts the web server anew.
/// </summary>
[RequiresPermission(Permission.MachineEdit)]
[HumanOnly]
[MessageSummary("Give the apps of a server https addresses, by a web server on its ports 80 and 443.")]
[NotPlannable("only a person opens ports of a server")]
[ChangeRisk(ChangeRisk.High)]
public class TurnOnServerHttpsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Machine)]
    [FromRouteValue("machineId")]
    public int MachineId { get; set; }

    /// <summary>A domain whose names all lead to this server (<c>*.apps.example.com</c> in the DNS), without the star. Or <see cref="PublicIp"/>.</summary>
    public string BaseDomain { get; set; }

    /// <summary>For whoever has no domain: the server's public IPv4 address. The names are then made from it by sslip.io, which belongs to somebody else.</summary>
    public string PublicIp { get; set; }

    /// <summary>The person agrees to what the refusal without it lists: open ports, and names that become public.</summary>
    public bool Accepted { get; set; }
}

public class TurnOnServerHttpsResponse : SquidResponse<ServerHttpsDto>
{
}

/// <summary>Removes the web server and frees ports 80 and 443. The apps stay online at their other address, and the certificates stay on the server for the next time. Answers at once.</summary>
[RequiresPermission(Permission.MachineEdit)]
[HumanOnly]
[MessageSummary("Give back ports 80 and 443 of a server; its apps lose their https addresses.")]
[NotPlannable("only a person takes addresses away")]
[ChangeRisk(ChangeRisk.High)]
public class TurnOffServerHttpsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Machine)]
    public int MachineId { get; set; }
}

public class TurnOffServerHttpsResponse : SquidResponse<ServerHttpsDto>
{
}

/// <summary>System-triggered: does on the server what a person asked for. Not exposed via a controller; it names the request and nothing else, and does nothing for one that is over.</summary>
[MessageSummary("Turn https on or off on a server.")]
[ChangeRisk(ChangeRisk.High)]
public class ApplyServerHttpsCommand : ICommand
{
    public int MachineId { get; set; }

    public int Attempt { get; set; }
}

public class ApplyServerHttpsResponse : SquidResponse
{
}
