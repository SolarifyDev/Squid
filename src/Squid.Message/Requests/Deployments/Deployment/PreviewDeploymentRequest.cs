using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.Message.Requests.Deployments.Deployment;

[RequiresPermission(Permission.DeploymentView, ThroughRoleOnly = true)]
[MessageSummary("Preview what deploying a release to an environment would do.")]
public class PreviewDeploymentRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public DeploymentRequestPayload DeploymentRequestPayload { get; set; } = new();
}

public class PreviewDeploymentResponse : DeploymentPreviewResult, IResponse;
