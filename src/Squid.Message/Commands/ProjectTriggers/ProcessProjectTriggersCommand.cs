using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

/// <summary>System-triggered sweep: scans due project triggers and executes or dispatches pending trigger runs. Not exposed via a controller.</summary>
[MessageSummary("Scan due project triggers and process pending trigger runs.")]
[ChangeRisk(ChangeRisk.Low)]
public sealed class ProcessProjectTriggersCommand : ICommand
{
}

public sealed class ProcessProjectTriggersResponse : SquidResponse
{
}
