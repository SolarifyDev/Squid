using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Release;

[RequiresPermission(Permission.ReleaseEdit)]
public class UpdateReleaseCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    public int Id { get; set; }
    public UpdateReleaseModel Release { get; set; }
}

public class UpdateReleaseResponse : SquidResponse<ReleaseDto>
{
}