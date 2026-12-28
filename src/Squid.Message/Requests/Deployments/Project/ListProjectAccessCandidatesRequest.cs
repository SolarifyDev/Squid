using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

/// <summary>
/// One page of the people and teams a project can be shared with. Of the project's space they are found by any part of their name; somebody outside it only by their whole user name, and a user name
/// that nobody uses is answered like any other text that finds nobody. For whoever decides about access to the project in every environment.
/// </summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("Find people and teams to share a project with.")]
public class ListProjectAccessCandidatesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>Part of a name, or a whole user name; everybody of the space when it is empty.</summary>
    public string Keyword { get; set; }
}

public class ListProjectAccessCandidatesResponse : SquidResponse<PagedResult<ProjectAccessCandidateDto>>
{
}
