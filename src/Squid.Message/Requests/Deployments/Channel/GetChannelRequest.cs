using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Channel;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Channel;

/// <summary>One channel of the request space; a channel of another space, or none, is not found.</summary>
[RequiresPermission(Permission.ChannelView)]
[MessageSummary("Get a channel of the current space.")]
public class GetChannelRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Channel)]
    public int Id { get; set; }
}

public class GetChannelResponse : SquidResponse<ChannelDto>
{
}
