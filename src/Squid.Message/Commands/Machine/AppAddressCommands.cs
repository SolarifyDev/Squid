using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Machines;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>System-triggered, every minute: finds the servers whose web server has to be told anew which name leads to which app. Not exposed via a controller.</summary>
[MessageSummary("Find the servers whose apps need their https addresses set up again.")]
[ChangeRisk(ChangeRisk.High)]
public class SweepAppAddressesCommand : ICommand
{
}

public class SweepAppAddressesResponse : SquidResponse
{
}

/// <summary>System-triggered: tells one server which name leads to which app, if that is still due. Not exposed via a controller.</summary>
[MessageSummary("Set up the https addresses of the apps on a server.")]
[ChangeRisk(ChangeRisk.High)]
public class ApplyAppAddressesCommand : ICommand
{
    public int MachineId { get; set; }
}

public class ApplyAppAddressesResponse : SquidResponse
{
}
