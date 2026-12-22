using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;

namespace Squid.Message.Models.Plans;

/// <summary>A plan waiting for, or given, a person's decision: the summary the server built when the apply was refused, as it was then.</summary>
public class PlanApprovalDto
{
    public string PlanId { get; set; }

    public int SpaceId { get; set; }

    public PlanApprovalStatus Status { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public PlanConfirmationDto Confirmation { get; set; }

    /// <summary>Who asked for the change: the caller origin and a label for it. Empty (origin <see cref="CallerOrigin.None"/>, no label) for a plan from before this was recorded.</summary>
    public PlanApprovalRequesterDto Requester { get; set; } = new();

    /// <summary>The assistant run that asked for it; null when no assistant run did.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The conversation that run belongs to, so a client can open it; null when no run asked or the run is gone.</summary>
    public Guid? ConversationId { get; set; }
}

/// <summary>Where a plan waiting for approval came from. <see cref="Label"/> is the name of the API key, or "Squid assistant"; null for a person.</summary>
public class PlanApprovalRequesterDto
{
    public CallerOrigin Origin { get; set; }

    public string Label { get; set; }
}
