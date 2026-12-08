using Squid.Message.Response;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Commands.OctopusImport;

/// <summary>
/// System-triggered sweep: returns every Importing session whose confirmation heartbeat stopped (its server died before it committed)
/// to Validated, so it can be imported again. Not exposed via a controller.
/// </summary>
[MessageSummary("Reopen Octopus imports whose server stopped before committing them.")]
[ChangeRisk(ChangeRisk.Medium)]
public class RecoverInterruptedOctopusImportConfirmationsCommand : ICommand
{
}

public class RecoverInterruptedOctopusImportConfirmationsResponse : SquidResponse<RecoverInterruptedOctopusImportConfirmationsResponseData>
{
}

public class RecoverInterruptedOctopusImportConfirmationsResponseData
{
    public int Recovered { get; set; }
}
