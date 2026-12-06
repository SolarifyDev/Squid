using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Release;

/// <summary>One page of a project's releases in the request space, newest first, optionally of one channel and of one exact version, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.ReleaseView)]
[MessageSummary("List the releases of a project.")]
public class ListReleasesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScope(ResourceKind.Channel)]
    public int? ChannelId { get; set; }

    /// <summary>Only the release of exactly this version (one per channel); empty lists every version.</summary>
    public string Version { get; set; }
}

public class ListReleasesResponse : SquidResponse<PagedResult<ReleaseListItemDto>>
{
}
