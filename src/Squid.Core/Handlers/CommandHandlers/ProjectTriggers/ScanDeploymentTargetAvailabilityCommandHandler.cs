using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public sealed class ScanDeploymentTargetAvailabilityCommandHandler(IDeploymentTargetAvailabilityScanner scanner)
    : ICommandHandler<ScanDeploymentTargetAvailabilityCommand, ScanDeploymentTargetAvailabilityResponse>
{
    public async Task<ScanDeploymentTargetAvailabilityResponse> Handle(IReceiveContext<ScanDeploymentTargetAvailabilityCommand> context, CancellationToken cancellationToken)
    {
        await scanner.ScanAsync(ProjectTriggerRunPolicy.MaxBatchSize, cancellationToken).ConfigureAwait(false);

        return new ScanDeploymentTargetAvailabilityResponse();
    }
}
