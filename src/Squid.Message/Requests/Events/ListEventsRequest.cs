using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.Events;

/// <summary>One page of the request space's audit events, newest first, with the filters of the event feed, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.ProjectView, ThroughRoleOnly = true)]
[MessageSummary("List the audit events of the current space.")]
public class ListEventsRequest : PagedRequest, IRequest, ISpaceScoped, IEventFilter
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }

    [ResourceScope(ResourceKind.Release)]
    public int? ReleaseId { get; set; }

    [ResourceScope(ResourceKind.Deployment)]
    public int? DeploymentId { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    public int? EnvironmentId { get; set; }

    [ResourceScope(ResourceKind.Machine)]
    public int? MachineId { get; set; }

    /// <summary>Only document events of this type (DeploymentAccount, Certificate, Machine, ...), as named in the references.</summary>
    public string DocumentType { get; set; }

    /// <summary>Only document events of the document with this id; events recorded before the id was stored do not match.</summary>
    public int? DocumentId { get; set; }

    /// <summary>Only events older than the event with this id.</summary>
    public long? BeforeId { get; set; }
}

public class ListEventsResponse : SquidResponse<PagedResult<EventDto>>
{
}
