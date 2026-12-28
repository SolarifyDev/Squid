using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.Message.Requests.Deployments.Deployment;

/// <summary>
/// What a deployment of a release to an environment would do, read without deploying: the deployment request's own fields, flat, so a
/// canonical GET takes them as plain query parameters (<c>releaseId</c>, <c>environmentId</c>, repeated <c>specificMachineIds</c>, ...).
/// </summary>
[RequiresPermission(Permission.DeploymentView, ThroughRoleOnly = true)]
[MessageSummary("Preview what deploying a release to an environment would do.")]
public class GetDeploymentPreviewRequest : DeploymentRequestPayload, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetDeploymentPreviewResponse : DeploymentPreviewResult, IResponse;
