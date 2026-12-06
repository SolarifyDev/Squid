using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Environment;

/// <summary>One environment of the request space; an environment of another space, or none, is not found.</summary>
[RequiresPermission(Permission.EnvironmentView)]
[MessageSummary("Get an environment of the current space.")]
public class GetEnvironmentRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    public int Id { get; set; }
}

public class GetEnvironmentResponse : SquidResponse<EnvironmentDto>
{
}
