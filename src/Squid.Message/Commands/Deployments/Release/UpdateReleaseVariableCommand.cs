using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Release;

[RequiresPermission(Permission.ReleaseEdit)]
[MessageSummary("Refresh a release's variable snapshot from its project.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateReleaseVariableCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    [FromRouteValue("id")]
    public int ReleaseId { get; set; }
}

public class UpdateReleaseVariableResponse : SquidResponse
{
}