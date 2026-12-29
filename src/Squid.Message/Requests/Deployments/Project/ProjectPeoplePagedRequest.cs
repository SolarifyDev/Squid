namespace Squid.Message.Requests.Deployments.Project;

/// <summary>A page of people on a project, or the one person asked about: whoever wants to know about somebody, themselves say, need not read every page.</summary>
public abstract class ProjectPeoplePagedRequest : PagedRequest
{
    /// <summary>Only this person; empty when the list would not name them.</summary>
    public int? UserId { get; set; }
}
