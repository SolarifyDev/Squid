using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>No approval of this caller has the plan id: it was never recorded (no apply of the plan was refused for want of confirmation), was purged, or belongs to someone else (never told apart). Nothing changed.</summary>
public sealed class PlanApprovalNotFoundException(string planId) : InvalidOperationException("No plan of yours waiting for approval has that id"), IResourceNotFoundException
{
    public const string ErrorKind = "PlanApprovalNotFound";

    public string PlanId { get; } = planId;
}
