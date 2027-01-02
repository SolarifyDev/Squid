using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public sealed class ScanDeploymentTargetAvailabilityCommandHandler(IDeploymentTargetAvailabilityScanner scanner)
    : ICommandHandler<ScanDeploymentTargetAvailabilityCommand, ScanDeploymentTargetAvailabilityResponse>
{
    internal static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(50);

    public async Task<ScanDeploymentTargetAvailabilityResponse> Handle(IReceiveContext<ScanDeploymentTargetAvailabilityCommand> context, CancellationToken cancellationToken)
    {
        await scanner.DrainAsync(DrainBudget, cancellationToken).ConfigureAwait(false);

        return new ScanDeploymentTargetAvailabilityResponse();
    }
}
