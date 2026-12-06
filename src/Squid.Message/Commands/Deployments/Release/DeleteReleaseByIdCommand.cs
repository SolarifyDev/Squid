using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Release;

/// <summary>Deletes one release; a missing release is not found.</summary>
[RequiresPermission(Permission.ReleaseDelete)]
[MessageSummary("Delete a release.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteReleaseByIdCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Release)]
    public int Id { get; set; }
}

public class DeleteReleaseByIdResponse : SquidResponse
{
}
