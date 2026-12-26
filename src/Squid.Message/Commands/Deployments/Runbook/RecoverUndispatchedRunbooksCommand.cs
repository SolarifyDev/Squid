using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

/// <summary>
/// System-triggered sweep: closes Pending Runbook tasks whose background dispatch was never
/// confirmed within the grace period. Not exposed via a controller.
/// </summary>
[MessageSummary("Close Pending Runbook tasks whose background dispatch was never confirmed.")]
[ChangeRisk(ChangeRisk.Low)]
public sealed class RecoverUndispatchedRunbooksCommand : ICommand
{
    public TimeSpan DispatchGracePeriod { get; set; } = TimeSpan.FromMinutes(5);
}

public sealed class RecoverUndispatchedRunbooksResponse : SquidResponse;
