using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Channel;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Channel;

/// <summary>One page of the request space's channels, optionally of one project and those whose name contains <see cref="Keyword"/>, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.ChannelView)]
[MessageSummary("List the channels of the current space.")]
public class ListChannelsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }

    public string Keyword { get; set; }
}

public class ListChannelsResponse : SquidResponse<PagedResult<ChannelDto>>
{
}
