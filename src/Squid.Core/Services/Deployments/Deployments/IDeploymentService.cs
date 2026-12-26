using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Events.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Deployment;

namespace Squid.Core.Services.Deployments.Deployments;

public interface IDeploymentService : IScopedDependency
{
    Task<DeploymentCreatedEvent> CreateDeploymentAsync(CreateDeploymentCommand command, CancellationToken cancellationToken = default);

    /// <summary>Persists the validated deployment and task inside the caller's transaction. The trigger dispatcher owns enqueue after commit.</summary>
    Task<DeploymentCreatedEvent> CreateDeploymentForTriggerAsync(CreateDeploymentCommand command, CancellationToken cancellationToken = default);

    Task<DeploymentCreatedEvent> CreateTargetAutoDeploymentAsync(
        CreateDeploymentCommand command, SuccessfulTriggerDeployment baseline, CancellationToken cancellationToken = default);

    Task<DeploymentPreviewResult> PreviewDeploymentAsync(DeploymentRequestPayload deploymentRequestPayload, CancellationToken cancellationToken = default);

    /// <summary>The checks <see cref="CreateDeploymentAsync"/> makes before it writes anything, on the payload it would store, without creating anything.</summary>
    Task<DeploymentPreviewResult> PreviewCreateDeploymentAsync(CreateDeploymentCommand command, CancellationToken cancellationToken = default);

    Task<GetDeploymentResponse> GetDeploymentByIdAsync(GetDeploymentRequest request, CancellationToken cancellationToken = default);
}
