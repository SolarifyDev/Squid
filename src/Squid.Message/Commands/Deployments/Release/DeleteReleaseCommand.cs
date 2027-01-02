using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Release;

[RequiresPermission(Permission.ReleaseDelete)]
[MessageSummary("Delete a release.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteReleaseCommand : ICommand, ISpaceScoped
{
    /// <summary>Explicitly authorize permanent deletion of inactive, superseded deployment history.</summary>
    public bool DeleteDeployments { get; set; }

    public int? ExpectedDeploymentCount { get; set; }

    /// <summary>Required with DeleteDeployments. Use the deployment version from the release detail.</summary>
    public string ExpectedDeploymentVersion { get; set; }

    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    public int ReleaseId { get; set; }
}

public class DeleteReleaseResponse : SquidResponse
{
}
