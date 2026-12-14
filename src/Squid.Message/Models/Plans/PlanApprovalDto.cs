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
}
