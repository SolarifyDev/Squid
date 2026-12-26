using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

/// <summary>System-triggered sweep: consumes queued machine availability events for auto-deploy triggers. Not exposed via a controller.</summary>
[MessageSummary("Scan deployment target availability events for auto-deploy triggers.")]
[ChangeRisk(ChangeRisk.Low)]
public sealed class ScanDeploymentTargetAvailabilityCommand : ICommand
{
}

public sealed class ScanDeploymentTargetAvailabilityResponse : SquidResponse
{
}
