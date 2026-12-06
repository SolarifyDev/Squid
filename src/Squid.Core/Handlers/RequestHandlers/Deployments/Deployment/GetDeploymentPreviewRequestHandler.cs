using Squid.Core.Services.Deployments.Deployments;
using Squid.Message.Requests.Deployments.Deployment;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Deployment;

public class GetDeploymentPreviewRequestHandler(IDeploymentService deploymentService) : IRequestHandler<GetDeploymentPreviewRequest, GetDeploymentPreviewResponse>
{
    public async Task<GetDeploymentPreviewResponse> Handle(IReceiveContext<GetDeploymentPreviewRequest> context, CancellationToken cancellationToken)
    {
        var preview = await deploymentService.PreviewDeploymentAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetDeploymentPreviewResponse
        {
            CanDeploy = preview.CanDeploy,
            BlockingReasons = preview.BlockingReasons,
            AvailableMachineCount = preview.AvailableMachineCount,
            LifecycleId = preview.LifecycleId,
            AllowedEnvironmentIds = preview.AllowedEnvironmentIds,
            CandidateTargets = preview.CandidateTargets,
            ExcludedTargets = preview.ExcludedTargets,
            Steps = preview.Steps,
            PromptedVariables = preview.PromptedVariables
        };
    }
}
