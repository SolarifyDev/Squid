using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Message.Requests.ProjectTriggers;

public abstract class ProjectTriggerPageRequest : PagedRequest, IRequest, IProjectTriggerProjectScope
{
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }
}
